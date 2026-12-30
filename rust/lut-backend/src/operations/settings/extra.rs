// ---------- config backup ----------

const BACKUP_FORMAT: &str = "mediatools-config-backup";
const MAX_BACKUP_BYTES: u64 = 8 * 1024 * 1024;
const MAX_RETAINED_BACKUPS: usize = 10;
const PHOTO_FILES: [&str; 3] = [
    "photo-layout-orientation.json",
    "photo-layout-watermark.json",
    "photo-layout-export-settings.json",
];

fn append_warning(warning: &mut Option<String>, line: &str) {
    match warning {
        Some(existing) if !existing.trim().is_empty() => {
            existing.push_str("\r\n");
            existing.push_str(line);
        }
        _ => *warning = Some(line.to_string()),
    }
}

fn write_text_atomic(path: &Path, content: &str) -> OpResult<()> {
    if let Some(parent) = path.parent() { fs::create_dir_all(parent).map_err(OpError::io)?; }
    let temp = path.with_file_name(format!(
        "{}.{}.tmp",
        path.file_name().and_then(|s| s.to_str()).unwrap_or("file"),
        new_guid().replace('-', "")
    ));
    let result = (|| -> OpResult<()> {
        let mut file = OpenOptions::new().write(true).create_new(true).open(&temp).map_err(OpError::io)?;
        file.write_all(content.as_bytes()).map_err(OpError::io)?;
        file.flush().map_err(OpError::io)?;
        file.sync_all().map_err(OpError::io)?;
        drop(file);
        fs::rename(&temp, path).map_err(|e| OpError::new(if e.kind() == std::io::ErrorKind::PermissionDenied { "U" } else { "IO" }, e.to_string()))?;
        Ok(())
    })();
    if result.is_err() { let _ = fs::remove_file(&temp); }
    result
}

fn write_json_atomic(path: &Path, value: &Value) -> OpResult<()> {
    let text = pretty_json(value);
    write_text_atomic(path, &text)
}

fn get_ci<'a>(obj: &'a Map<String, Value>, name: &str) -> Option<&'a Value> {
    if let Some(v) = obj.get(name) { return Some(v); }
    obj.iter().find(|(k, _)| k.eq_ignore_ascii_case(name)).map(|(_, v)| v)
}

fn parser_source_normalize(raw: &str) -> &'static str {
    if raw.trim().eq_ignore_ascii_case("flyparse") { "flyparse" } else { "parse-video" }
}

fn canonical_parser_options_from_raw(raw: &Map<String, Value>) -> Value {
    let s = |key: &str, default: &str| -> String {
        get_ci(raw, key).and_then(Value::as_str).map(|v| v.to_string()).unwrap_or_else(|| default.to_string())
    };
    let b = |key: &str, default: bool| -> bool {
        get_ci(raw, key).and_then(Value::as_bool).unwrap_or(default)
    };
    json!({
        "DownloadDirectory": s("DownloadDirectory", ""),
        "DownloadMode": s("DownloadMode", "manual"),
        "ParseSource": s("ParseSource", "parse-video"),
        "OpenFolderAfterDownload": b("OpenFolderAfterDownload", false),
        "AutoDownloadAudio": b("AutoDownloadAudio", true),
        "AutoDownloadVideo": b("AutoDownloadVideo", true),
        "AutoDownloadImage": b("AutoDownloadImage", true),
        "AutoDownloadText": b("AutoDownloadText", false)
    })
}

fn normalize_parser_options(raw: &Value) -> OpResult<Value> {
    let Some(obj) = raw.as_object() else { return Err(OpError::new("I", "备份字段格式无效（已保留现有配置）：parserOptions 不是对象。")); };
    for key in ["DownloadDirectory", "DownloadMode", "ParseSource"] {
        if let Some(v) = get_ci(obj, key) { if !v.is_string() && !v.is_null() {
            return Err(OpError::new("I", "备份字段格式无效（已保留现有配置）：parserOptions 字段类型错误。"));
        } }
    }
    for key in ["OpenFolderAfterDownload", "AutoDownloadAudio", "AutoDownloadVideo", "AutoDownloadImage", "AutoDownloadText"] {
        if let Some(v) = get_ci(obj, key) { if !v.is_boolean() && !v.is_null() {
            return Err(OpError::new("I", "备份字段格式无效（已保留现有配置）：parserOptions 字段类型错误。"));
        } }
    }
    let mut out = canonical_parser_options_from_raw(obj);
    if let Some(map) = out.as_object_mut() {
        let dir = map.get("DownloadDirectory").and_then(Value::as_str).unwrap_or("").trim().to_string();
        set_str(map, "DownloadDirectory", dir);
        let mode_raw = map.get("DownloadMode").and_then(Value::as_str).unwrap_or("").trim().to_string();
        set_str(map, "DownloadMode", if mode_raw.is_empty() { "manual".to_string() } else { mode_raw });
        let src_raw = map.get("ParseSource").and_then(Value::as_str).unwrap_or("");
        set_str(map, "ParseSource", parser_source_normalize(src_raw));
    }
    Ok(out)
}

fn read_export_sections(config_dir: &Path, mut warning: Option<String>) -> (Option<Value>, Option<Value>, Option<Value>, Option<String>) {
    let mut boss_key: Option<Value> = None;
    let bk_path = config_dir.join("bosskey.json");
    if bk_path.exists() {
        match fs::read_to_string(&bk_path) {
            Ok(text) => match serde_json::from_str::<Value>(&text) {
                Ok(v) if v.is_object() => boss_key = Some(v),
                Ok(_) => {}
                Err(e) => append_warning(&mut warning, &format!("老板键配置暂不可读，已跳过该段：{e}")),
            },
            Err(e) if e.kind() == std::io::ErrorKind::PermissionDenied || e.kind() == std::io::ErrorKind::Other => {
                append_warning(&mut warning, &format!("老板键配置暂不可读，已跳过该段：{e}"));
            }
            Err(_) => {}
        }
    }
    let mut layout_map: Map<String, Value> = Map::new();
    let names = ["orientation", "watermark", "exportSettings"];
    for (i, file) in PHOTO_FILES.iter().enumerate() {
        let path = config_dir.join(file);
        if !path.exists() { continue; }
        match fs::read_to_string(&path) {
            Ok(text) => match serde_json::from_str::<Value>(&text) {
                Ok(v) if v.is_object() => { layout_map.insert(names[i].into(), v); }
                Ok(_) => {}
                Err(_) => append_warning(&mut warning, &format!("拼版配置 {file} 读取失败，已跳过。")),
            },
            Err(e) if e.kind() == std::io::ErrorKind::PermissionDenied || e.kind() == std::io::ErrorKind::Other => {
                append_warning(&mut warning, &format!("拼版配置 {file} 读取失败，已跳过。"));
            }
            Err(_) => {}
        }
    }
    let photo_layout = if layout_map.is_empty() { None } else { Some(Value::Object(layout_map)) };
    let mut parser_options: Option<Value> = None;
    let hist_path = config_dir.join("asset-parser").join("history.json");
    if hist_path.exists() {
        match fs::read_to_string(&hist_path) {
            Ok(text) => match serde_json::from_str::<Value>(&text) {
                Ok(v) if v.is_object() => {
                    let obj = v.as_object().unwrap();
                    if let Some(opts) = get_ci(obj, "Options").and_then(Value::as_object) {
                        parser_options = Some(canonical_parser_options_from_raw(opts));
                    } else if get_ci(obj, "Options").is_none() || get_ci(obj, "Options").map(|v| v.is_null()).unwrap_or(false) {
                        let empty = Map::new();
                        parser_options = Some(canonical_parser_options_from_raw(&empty));
                    } else {
                        append_warning(&mut warning, "素材解析下载目录设置暂不可读，已跳过。");
                    }
                }
                Ok(_) => append_warning(&mut warning, "素材解析下载目录设置暂不可读，已跳过。"),
                Err(_) => append_warning(&mut warning, "素材解析下载目录设置暂不可读，已跳过。"),
            },
            Err(e) if e.kind() == std::io::ErrorKind::PermissionDenied || e.kind() == std::io::ErrorKind::Other => {
                append_warning(&mut warning, "素材解析下载目录设置暂不可读，已跳过。");
            }
            Err(_) => {}
        }
    }
    (boss_key, photo_layout, parser_options, warning)
}

fn op_backup_export(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let config_dir_raw = req_str(p, "configDir")?;
        let output_raw = req_str(p, "outputPath")?;
        let mut settings: Value = serde_json::from_str(req_str(p, "settingsJson")?).map_err(|e| OpError::new("J", e.to_string()))?;
        let Some(settings_obj) = settings.as_object_mut() else { return Err(OpError::new("J", "设置根节点必须是对象。")); };
        settings_obj.insert("LegacyMigration".into(), Value::Null);
        if let Some(sorter) = settings_obj.get_mut("Sorter").and_then(Value::as_object_mut) {
            set_str(sorter, "LastManifestPath", "");
        }
        normalize_settings(&mut settings)?;
        let config_dir = PathBuf::from(full_path_windows(config_dir_raw).ok_or_else(|| OpError::new("A", "配置目录不能为空。"))?);
        let output_path = PathBuf::from(full_path_windows(output_raw).ok_or_else(|| OpError::new("A", "导出路径不能为空。"))?);
        let app_version = opt_str(p, "appVersion").unwrap_or("").to_string();
        let mut warning: Option<String> = None;
        let (boss_key, photo_layout, parser_options, w) = read_export_sections(&config_dir, warning);
        warning = w;
        let login_state: Option<Value> = match opt_str(p, "loginStateJson") {
            Some(text) if !text.trim().is_empty() => serde_json::from_str(text).ok(),
            _ => None,
        };
        if let Some(login_warning) = opt_str(p, "loginWarning") {
            if !login_warning.is_empty() { append_warning(&mut warning, login_warning); }
        }
        let contains_credentials = login_state.as_ref().map(|v| {
            let obj = v.as_object();
            let email = obj.and_then(|o| get_ci(o, "Email")).and_then(Value::as_str).unwrap_or("");
            let password = obj.and_then(|o| get_ci(o, "Password")).and_then(Value::as_str).unwrap_or("");
            let session = obj.and_then(|o| get_ci(o, "SessionId")).and_then(Value::as_str).unwrap_or("");
            !email.trim().is_empty() || !password.is_empty() || !session.is_empty()
        }).unwrap_or(false);
        let mut envelope = Map::new();
        envelope.insert("format".into(), json!(BACKUP_FORMAT));
        envelope.insert("backupVersion".into(), json!(1));
        envelope.insert("exportedAt".into(), json!(format!("{}+00:00", strike_now())));
        envelope.insert("appVersion".into(), json!(app_version));
        envelope.insert("containsCredentials".into(), json!(contains_credentials));
        envelope.insert("settings".into(), settings);
        if let Some(v) = &boss_key { envelope.insert("bossKey".into(), v.clone()); }
        if let Some(v) = &photo_layout { envelope.insert("photoLayout".into(), v.clone()); }
        if let Some(v) = &parser_options { envelope.insert("parserOptions".into(), v.clone()); }
        if contains_credentials {
            if let Some(v) = &login_state { envelope.insert("loginState".into(), v.clone()); }
        }
        if let Some(parent) = output_path.parent() { fs::create_dir_all(parent).map_err(OpError::io)?; }
        write_json_atomic(&output_path, &Value::Object(envelope.clone()))?;
        Ok(json!({
            "outputPath": output_path.to_string_lossy(),
            "containsCredentials": contains_credentials,
            "hasBossKey": boss_key.is_some(),
            "hasPhotoLayout": photo_layout.is_some(),
            "hasParserOptions": parser_options.is_some(),
            "warning": warning
        }))
    })())
}

fn prepare_import(input_raw: &str) -> OpResult<Value> {
    if input_raw.trim().is_empty() { return Err(OpError::new("I", "请选择一个 .json 备份文件。")); }
    let input_path = PathBuf::from(full_path_windows(input_raw).ok_or_else(|| OpError::new("I", "请选择一个 .json 备份文件。"))?);
    let ext_ok = input_path.extension().and_then(|s| s.to_str()).map(|s| s.eq_ignore_ascii_case("json")).unwrap_or(false);
    if !ext_ok { return Err(OpError::new("I", "导入只接受单个 .json 文件。")); }
    if !input_path.exists() { return Err(OpError::new("NF", "找不到指定的备份文件。")); }
    let meta = fs::metadata(&input_path).map_err(OpError::io)?;
    if meta.len() == 0 { return Err(OpError::new("I", "备份文件为空，未修改现有配置。")); }
    if meta.len() > MAX_BACKUP_BYTES { return Err(OpError::new("I", "备份文件过大（超过 8 MB），未修改现有配置。")); }
    let bytes = fs::read(&input_path).map_err(OpError::io)?;
    let bytes = if bytes.starts_with(&[0xEF, 0xBB, 0xBF]) { &bytes[3..] } else { &bytes[..] };
    let raw = String::from_utf8_lossy(bytes).into_owned();
    let root: Value = serde_json::from_str(&raw).map_err(|e| OpError::new("I", format!("备份文件不是有效的 JSON（已保留现有配置）：{e}")))?;
    let Some(root_obj) = root.as_object() else {
        return Err(OpError::new("I", "备份文件根节点必须是 JSON 对象（已保留现有配置）。"));
    };

    if let Some(fmt_val) = get_ci(root_obj, "format") {
        if fmt_val.as_str().map(|s| s.eq_ignore_ascii_case(BACKUP_FORMAT)).unwrap_or(false) {
            let bv_ok = get_ci(root_obj, "backupVersion").and_then(Value::as_i64) == Some(1);
            if !bv_ok { return Err(OpError::new("I", "备份版本不受支持，未修改现有配置。")); }
            let settings_val = get_ci(root_obj, "settings").filter(|v| !v.is_null()).cloned();
            let mut settings = match settings_val {
                Some(Value::Object(m)) if m.get("Version").and_then(Value::as_i64) == Some(1) => Value::Object(m),
                Some(Value::Object(_)) => return Err(OpError::new("I", "备份中的设置段缺失或版本不受支持，未修改现有配置。")),
                Some(_) => return Err(OpError::new("I", "备份字段格式无效（已保留现有配置）：settings 不是对象。")),
                None => return Err(OpError::new("I", "备份中的设置段缺失或版本不受支持，未修改现有配置。")),
            };
            if let Some(sorter) = settings.get_mut("Sorter").and_then(Value::as_object_mut) {
                set_str(sorter, "LastManifestPath", "");
            }
            normalize_settings(&mut settings)?;

            let boss_key = match get_ci(root_obj, "bossKey") {
                None => None,
                Some(Value::Null) => None,
                Some(v) => Some(v.clone()),
            };
            let login_state = match get_ci(root_obj, "loginState") {
                None | Some(Value::Null) => None,
                Some(Value::Object(obj)) => {
                    let get_s = |name: &str| -> String {
                        get_ci(obj, name).and_then(Value::as_str).unwrap_or("").to_string()
                    };
                    let email = get_s("Email");
                    let password = get_s("Password");
                    let session = get_s("SessionId");
                    if email.chars().count() > 320 || password.chars().count() > 4096 || session.chars().count() > 8192 {
                        return Err(OpError::new("I", "备份中的登录态字段长度异常，未修改现有配置。"));
                    }
                    Some(json!({"Email": email, "Password": password, "SessionId": session}))
                }
                Some(_) => return Err(OpError::new("I", "备份字段格式无效（已保留现有配置）：loginState 不是对象。")),
            };
            let mut photo_layout: Option<Value> = None;
            match get_ci(root_obj, "photoLayout") {
                None | Some(Value::Null) => {}
                Some(Value::Object(layout)) => {
                    let mut out = Map::new();
                    if let Some(ori) = get_ci(layout, "orientation") {
                        if !(ori.is_null() || ori.is_object() || ori.is_number()) {
                            return Err(OpError::new("I", "备份字段 photoLayout.orientation 格式无效，未修改现有配置。"));
                        }
                        if !ori.is_null() { out.insert("orientation".into(), ori.clone()); }
                    }
                    for (field, label) in [("watermark", "photoLayout.watermark"), ("exportSettings", "photoLayout.exportSettings")] {
                        if let Some(v) = get_ci(layout, field) {
                            if !(v.is_null() || v.is_object()) {
                                return Err(OpError::new("I", format!("备份字段 {label} 必须是 JSON 对象，未修改现有配置。")));
                            }
                            if !v.is_null() { out.insert(field.into(), v.clone()); }
                        }
                    }
                    if !out.is_empty() { photo_layout = Some(Value::Object(out)); }
                }
                Some(_) => return Err(OpError::new("I", "备份字段格式无效（已保留现有配置）：photoLayout 不是对象。")),
            }
            let parser_options = match get_ci(root_obj, "parserOptions") {
                None | Some(Value::Null) => None,
                Some(v) => Some(normalize_parser_options(v)?),
            };
            return Ok(json!({
                "kind": "backup",
                "sourcePath": input_path.to_string_lossy(),
                "sourceFormat": "单 JSON 配置备份 v1",
                "settingsJson": serde_json::to_string(&settings).map_err(|e| OpError::new("J", e.to_string()))?,
                "bossKeyJson": boss_key.map(|v| serde_json::to_string(&v).unwrap_or_default()),
                "photoLayoutJson": photo_layout.map(|v| serde_json::to_string(&v).unwrap_or_default()),
                "parserOptionsJson": parser_options.map(|v| serde_json::to_string(&v).unwrap_or_default()),
                "loginStateJson": login_state.map(|v| serde_json::to_string(&v).unwrap_or_default()),
                "warning": Value::Null,
                "legacyBossKeyCandidate": false
            }));
        }
    }
    let has_legacy_ver = root_obj.get("SettingsVersion").and_then(Value::as_i64) == Some(1);
    if has_legacy_ver && !root_obj.contains_key("Version") {
        let source_path = input_path.to_string_lossy().to_string();
        let mut migrated = legacy_plan(&raw, &source_path)?;
        let mut boss_key_json: Option<String> = None;
        let mut legacy_candidate = false;
        if let Some(rec) = migrated.get("LegacyMigration") {
            let hotkey_ok = rec.get("HotkeyNeedsRebind").and_then(Value::as_bool) == Some(false);
            if let Some(candidate) = rec.get("BossKeyCandidate") {
                if hotkey_ok && candidate.is_object() {
                    boss_key_json = Some(serde_json::to_string(candidate).unwrap_or_default());
                    legacy_candidate = true;
                }
            }
        }
        if let Some(sorter) = migrated.get_mut("Sorter").and_then(Value::as_object_mut) {
            set_str(sorter, "LastManifestPath", "");
        }
        normalize_settings(&mut migrated)?;
        return Ok(json!({
            "kind": "legacyWpf",
            "sourcePath": source_path,
            "sourceFormat": "旧版 WPF settings.json",
            "settingsJson": serde_json::to_string(&migrated).map_err(|e| OpError::new("J", e.to_string()))?,
            "bossKeyJson": boss_key_json,
            "photoLayoutJson": Value::Null,
            "parserOptionsJson": Value::Null,
            "loginStateJson": Value::Null,
            "warning": "已按旧版 WPF 配置兼容迁移；请核对老板键与已失效路径。",
            "legacyBossKeyCandidate": legacy_candidate
        }));
    }
    if root_obj.get("Version").and_then(Value::as_i64) == Some(1) {
        let mut settings = root.clone();
        if let Some(sorter) = settings.get_mut("Sorter").and_then(Value::as_object_mut) {
            set_str(sorter, "LastManifestPath", "");
        }
        normalize_settings(&mut settings)?;
        return Ok(json!({
            "kind": "legacyWinUi",
            "sourcePath": input_path.to_string_lossy(),
            "sourceFormat": "旧版 WinUI settings.json",
            "settingsJson": serde_json::to_string(&settings).map_err(|e| OpError::new("J", e.to_string()))?,
            "bossKeyJson": Value::Null,
            "photoLayoutJson": Value::Null,
            "parserOptionsJson": Value::Null,
            "loginStateJson": Value::Null,
            "warning": "已兼容导入旧版 settings.json；老板键与登录态保持当前本机原状。",
            "legacyBossKeyCandidate": false
        }));
    }
    Err(OpError::new("I", "无法识别此 JSON 文件的格式或版本（已保留现有配置）。"))
}

fn op_backup_prepare_import(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        prepare_import(req_str(p, "inputPath")?)
    })())
}

fn create_pre_import_backup(config_dir: &Path, backups_dir: &Path) -> OpResult<PathBuf> {
    fs::create_dir_all(backups_dir).map_err(OpError::io)?;
    let stamp = strike_now();
    let mut folder = backups_dir.join(format!("before-import-{stamp}"));
    let mut seq = 1;
    while folder.exists() {
        folder = backups_dir.join(format!("before-import-{stamp}-{seq}"));
        seq += 1;
    }
    fs::create_dir_all(&folder).map_err(OpError::io)?;
    let mut entries: Vec<Value> = Vec::new();
    for rel in tracked_paths().iter().take(7) {
        let live = config_dir.join(rel);
        let existed = live.exists();
        entries.push(json!({"RelativePath": rel, "Existed": existed}));
        if existed {
            let backup_path = folder.join(rel);
            if let Some(parent) = backup_path.parent() { fs::create_dir_all(parent).map_err(OpError::io)?; }
            fs::copy(&live, &backup_path).map_err(OpError::io)?;
        }
    }
    let manifest = json!({"CreatedAt": format!("{}+00:00", stamp), "Files": entries});
    write_json_atomic(&folder.join("manifest.json"), &manifest)?;
    Ok(folder)
}

fn restore_from_backup(config_dir: &Path, backup_dir: &Path) -> OpResult<(i64, i64)> {
    let manifest_path = backup_dir.join("manifest.json");
    if !manifest_path.exists() {
        return Err(OpError::new("I", "备份目录缺少 manifest.json，无法自动回滚。"));
    }
    let text = fs::read_to_string(&manifest_path).map_err(OpError::io)?;
    let manifest: Value = serde_json::from_str(&text).map_err(|e| OpError::new("I", format!("备份清单损坏，无法自动回滚。{e}")))?;
    let files = manifest.get("Files").or_else(|| manifest.get("files")).and_then(Value::as_array)
        .ok_or_else(|| OpError::new("I", "备份清单损坏，无法自动回滚。"))?;
    let mut restored = 0i64;
    let mut deleted = 0i64;
    for entry in files {
        let Some(obj) = entry.as_object() else { return Err(OpError::new("I", "备份清单损坏，无法自动回滚。")); };
        let rel = obj.get("RelativePath").or_else(|| obj.get("relativePath")).and_then(Value::as_str).unwrap_or("");
        let existed = obj.get("Existed").or_else(|| obj.get("existed")).and_then(Value::as_bool).unwrap_or(false);
        if rel.trim().is_empty() || Path::new(rel).is_absolute() || rel.contains("..") || (rel.as_bytes().get(1) == Some(&b':')) {
            return Err(OpError::new("I", "备份清单包含非法路径，已中止回滚。"));
        }
        let live = config_dir.join(rel);
        if existed {
            let saved = backup_dir.join(rel);
            if !saved.exists() {
                return Err(OpError::new("NF", format!("备份文件缺失，无法回滚：{rel}")));
            }
            copy_atomically(&saved, &live)?;
            restored += 1;
        } else if live.exists() {
            fs::remove_file(&live).map_err(OpError::io)?;
            deleted += 1;
        }
    }
    Ok((restored, deleted))
}

fn parser_merge_write(config_dir: &Path, options: &Value) -> OpResult<()> {
    let path = config_dir.join("asset-parser").join("history.json");
    let mut history: Value = if path.exists() {
        match fs::read_to_string(&path).ok().and_then(|t| serde_json::from_str::<Value>(&t).ok()) {
            Some(v) if v.is_object() => v,
            _ => json!({}),
        }
    } else { json!({}) };
    let map = history.as_object_mut().unwrap();
    let old_opt_key = map.keys().find(|k| k.eq_ignore_ascii_case("Options")).cloned();
    if let Some(k) = old_opt_key { map.remove(&k); }
    let old_hist_key = map.keys().find(|k| k.eq_ignore_ascii_case("History")).cloned();
    let existing_history = old_hist_key.and_then(|k| map.get(&k)).and_then(Value::as_array).cloned().unwrap_or_default();
    if let Some(k) = map.keys().find(|k| k.eq_ignore_ascii_case("History")).cloned() { map.remove(&k); }
    map.insert("Options".into(), options.clone());
    map.insert("History".into(), Value::Array(existing_history));
    write_json_atomic(&path, &history)
}

fn op_backup_apply_import(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let config_dir_raw = req_str(p, "configDir")?;
        let config_dir = PathBuf::from(full_path_windows(config_dir_raw).ok_or_else(|| OpError::new("A", "配置目录不能为空。"))?);
        let backups_dir = config_dir.join("backups");
        let settings_text = req_str(p, "settingsJson")?;
        let mut settings: Value = serde_json::from_str(settings_text).map_err(|e| OpError::new("I", format!("设置文件结构无效（已保留现有配置）：{e}")))?;
        let kind = opt_str(p, "kind").unwrap_or("backup");
        if let Err(err) = normalize_settings(&mut settings) {
            if kind == "backup" || kind == "legacyWinUi" {
                let prefix = if kind == "backup" { "备份字段格式无效（已保留现有配置）：" } else { "设置文件结构无效（已保留现有配置）：" };
                return Err(OpError::new("I", format!("{prefix}{}", err.message)));
            }
            return Err(err);
        }
        let validation = validate_settings_structure(&settings);
        if let Err(msg) = validation {
            if kind == "backup" {
                return Err(OpError::new("I", format!("备份字段格式无效（已保留现有配置）：{msg}")));
            } else if kind == "legacyWinUi" {
                return Err(OpError::new("I", format!("设置文件结构无效（已保留现有配置）：{msg}")));
            } else if msg.contains("旧设置待迁移绑定") {
                return Err(OpError::new("I", msg));
            }
        }
        let boss_key = opt_str(p, "bossKeyJson").and_then(|s| serde_json::from_str::<Value>(s).ok());
        let photo_layout = opt_str(p, "photoLayoutJson").and_then(|s| serde_json::from_str::<Value>(s).ok());
        let parser_options = opt_str(p, "parserOptionsJson").and_then(|s| serde_json::from_str::<Value>(s).ok());
        let backup_dir = create_pre_import_backup(&config_dir, &backups_dir)?;
        let outcome = (|| -> OpResult<(bool, bool, bool)> {
            fs::create_dir_all(&config_dir).map_err(OpError::io)?;
            write_json_atomic(&config_dir.join("settings.json"), &settings)?;
            let mut restored_boss = false;
            let mut restored_layout = false;
            let mut restored_parser = false;
            if let Some(bk) = &boss_key {
                write_json_atomic(&config_dir.join("bosskey.json"), bk)?;
                restored_boss = true;
            }
            if let Some(layout) = &photo_layout {
                if let Some(obj) = layout.as_object() {
                    for (key, file) in [("orientation", PHOTO_FILES[0]), ("watermark", PHOTO_FILES[1]), ("exportSettings", PHOTO_FILES[2])] {
                        if let Some(v) = get_ci(obj, key) {
                            if !v.is_null() {
                                write_json_atomic(&config_dir.join(file), v)?;
                                restored_layout = true;
                            }
                        }
                    }
                }
            }
            if let Some(opts) = &parser_options {
                parser_merge_write(&config_dir, opts)?;
                restored_parser = true;
            }
            Ok((restored_boss, restored_layout, restored_parser))
        })();
        match outcome {
            Ok((restored_boss, restored_layout, restored_parser)) => Ok(json!({
                "backupDirectory": backup_dir.to_string_lossy(),
                "restoredBossKey": restored_boss,
                "restoredPhotoLayout": restored_layout,
                "restoredParserOptions": restored_parser
            })),
            Err(err) => {
                let _ = restore_from_backup(&config_dir, &backup_dir);
                Err(err)
            }
        }
    })())
}

fn validate_settings_structure(settings: &Value) -> Result<(), String> {
    let map = settings.as_object().ok_or_else(|| "settings 不是对象。".to_string())?;
    for key in ["ThemeMode", "CustomAccentColor", "UiFontFamily", "OnnxModelPath", "OnnxRuntimePath"] {
        if let Some(v) = map.get(key) { if !v.is_string() && !v.is_null() { return Err(format!("{key} 类型错误。")); } }
    }
    if let Some(v) = map.get("Version") { if !v.is_i64() && !v.is_u64() { return Err("Version 类型错误。".into()); } }
    for key in ["Startup", "Tools", "Sorter", "Resolve", "Shell", "Workspace", "Updates", "Watermark", "FormatConvert", "AiAccess"] {
        if let Some(v) = map.get(key) { if !v.is_object() && !v.is_null() { return Err(format!("{key} 类型错误。")); } }
    }
    if let Some(dict) = map.get("ToolInstallations") {
        if !dict.is_object() && !dict.is_null() { return Err("ToolInstallations 类型错误。".into()); }
        if let Some(d) = dict.as_object() {
            for (_, v) in d {
                if v.is_null() { continue; }
                let Some(rec) = v.as_object() else { return Err("ToolInstallations 项类型错误。".into()); };
                for f in ["Path", "Version"] {
                    if let Some(fv) = rec.get(f) { if !fv.is_string() && !fv.is_null() { return Err("ToolInstallations 字段类型错误。".into()); } }
                }
            }
        }
    }
    if let Some(legacy) = map.get("LegacyMigration") {
        if !legacy.is_object() && !legacy.is_null() { return Err("LegacyMigration 类型错误。".into()); }
        if let Some(l) = legacy.as_object() {
            if let Some(v) = l.get("PendingBindings") {
                if v.is_null() { return Err("旧设置待迁移绑定包含空列表或空项，已切换为只读，原文件未改动。".into()); }
                let Some(arr) = v.as_array() else { return Err("LegacyMigration.PendingBindings 类型错误。".into()); };
                if arr.iter().any(|item| item.is_null() || !item.is_object()) { return Err("旧设置待迁移绑定包含空列表或空项，已切换为只读，原文件未改动。".into()); }
            }
        }
    }
    if let Some(sorter) = map.get("Sorter").and_then(Value::as_object) {
        for key in ["OrientationMode", "GroupMode", "Workers", "AccurateSamples"] {
            if let Some(v) = sorter.get(key) { if !v.is_i64() && !v.is_u64() { return Err(format!("Sorter.{key} 类型错误。")); } }
        }
        for key in ["SortByOrientation", "DryRun", "EnableDirectMl", "DeleteOriginalsAfterVerify", "FixWrongRotation"] {
            if let Some(v) = sorter.get(key) { if !v.is_boolean() && !v.is_null() { return Err(format!("Sorter.{key} 类型错误。")); } }
        }
    }
    if let Some(shell) = map.get("Shell").and_then(Value::as_object) {
        for key in ["Width", "Height"] {
            if let Some(v) = shell.get(key) { if !v.is_number() { return Err(format!("Shell.{key} 类型错误。")); } }
        }
    }
    if let Some(ws) = map.get("Workspace").and_then(Value::as_object) {
        for key in ["FavoriteLuts", "RecentLuts"] {
            if let Some(v) = ws.get(key) { if !v.is_array() && !v.is_null() { return Err(format!("Workspace.{key} 类型错误。")); } }
        }
    }
    if let Some(wm) = map.get("Watermark").and_then(Value::as_object) {
        if let Some(v) = wm.get("Presets") { if !v.is_array() && !v.is_null() { return Err("Watermark.Presets 类型错误。".into()); } }
        if let Some(v) = wm.get("JpegQuality") { if !v.is_i64() && !v.is_u64() { return Err("Watermark.JpegQuality 类型错误。".into()); } }
        if let Some(v) = wm.get("OutputFormat") { if !v.is_i64() && !v.is_u64() { return Err("Watermark.OutputFormat 类型错误。".into()); } }
    }
    Ok(())
}

fn find_latest_backup(backups_dir: &Path) -> Option<PathBuf> {
    if !backups_dir.exists() { return None; }
    let mut candidates: Vec<(String, PathBuf)> = Vec::new();
    for entry in fs::read_dir(backups_dir).ok()?.flatten() {
        let name = entry.file_name().to_string_lossy().to_string();
        let low = name.to_lowercase();
        if !low.starts_with("before-import-") { continue; }
        let path = entry.path();
        if path.join("manifest.json").is_file() {
            candidates.push((low, path));
        }
    }
    candidates.sort_by(|a, b| b.0.cmp(&a.0));
    candidates.into_iter().next().map(|(_, p)| p)
}

fn prune_backups(backups_dir: &Path) {
    if !backups_dir.exists() { return; }
    let mut candidates: Vec<(String, PathBuf)> = Vec::new();
    let Ok(entries) = fs::read_dir(backups_dir) else { return; };
    for entry in entries.flatten() {
        let name = entry.file_name().to_string_lossy().to_string();
        let low = name.to_lowercase();
        if !low.starts_with("before-import-") { continue; }
        let path = entry.path();
        if path.join("manifest.json").is_file() {
            candidates.push((low, path));
        }
    }
    candidates.sort_by(|a, b| b.0.cmp(&a.0));
    for (_, path) in candidates.into_iter().skip(MAX_RETAINED_BACKUPS) {
        let _ = fs::remove_dir_all(path);
    }
}

fn check_dir(list: &mut Vec<Value>, label: &str, key: &str, path: &str) {
    if path.trim().is_empty() { return; }
    if !Path::new(path).is_dir() {
        list.push(json!({"label": label, "key": key, "path": path, "isDirectory": true}));
    }
}

fn check_file(list: &mut Vec<Value>, label: &str, key: &str, path: &str, allow_builtin: bool) {
    if path.trim().is_empty() { return; }
    if allow_builtin && path.to_ascii_lowercase().starts_with("builtin:") { return; }
    if !Path::new(path).is_file() {
        list.push(json!({"label": label, "key": key, "path": path, "isDirectory": false}));
    }
}

fn find_invalid_paths(settings: &Value, parser_options: Option<&Value>) -> Vec<Value> {
    let mut list: Vec<Value> = Vec::new();
    let s = |v: Option<&Value>, key: &str| -> String {
        v.and_then(Value::as_object).and_then(|o| o.get(key)).and_then(Value::as_str).unwrap_or("").to_string()
    };
    let ws = settings.get("Workspace");
    let sorter = settings.get("Sorter");
    let resolve = settings.get("Resolve");
    let watermark = settings.get("Watermark");
    let fc = settings.get("FormatConvert");
    check_dir(&mut list, "收卡默认根目录", "ingest", &s(ws, "IngestDestinationRoot"));
    check_dir(&mut list, "剪映草稿目录", "draft", &s(ws, "DraftRoot"));
    check_dir(&mut list, "LUT 文件夹库", "lut-folder", &s(ws, "LutFolder"));
    check_dir(&mut list, "素材整理上次目录", "sorter", &s(sorter, "LastRoot"));
    check_dir(&mut list, "达芬奇输出目录", "resolve-out", &s(resolve, "OutputDirectory"));
    check_dir(&mut list, "水印自定义输出目录", "watermark-out", &s(watermark, "CustomOutputDirectory"));
    check_dir(&mut list, "格式转换输出目录", "format-convert-out", &s(fc, "OutputDirectory"));
    if let Some(po) = parser_options {
        check_dir(&mut list, "素材解析下载目录", "parser-download", &s(Some(po), "DownloadDirectory"));
    }
    check_file(&mut list, "最近剪映草稿", "recent-draft", &s(ws, "LastSelectedDraft"), false);
    check_file(&mut list, "最近 LUT 文件", "recent-lut", &s(ws, "LutPath"), true);
    check_file(&mut list, "最近参考素材", "recent-ref", &s(ws, "ReferencePath"), false);
    if let Some(arr) = ws.and_then(Value::as_object).and_then(|o| o.get("FavoriteLuts")).and_then(Value::as_array) {
        for v in arr { if let Some(p) = v.as_str() { check_file(&mut list, "收藏 LUT", "favorite-lut", p, true); } }
    }
    if let Some(arr) = ws.and_then(Value::as_object).and_then(|o| o.get("RecentLuts")).and_then(Value::as_array) {
        for v in arr { if let Some(p) = v.as_str() { check_file(&mut list, "最近使用 LUT", "recent-lut-item", p, true); } }
    }
    let tools = settings.get("Tools");
    check_file(&mut list, "工具 ffmpeg", "tool-ffmpeg", &s(tools, "FfmpegPath"), false);
    check_file(&mut list, "工具 ffprobe", "tool-ffprobe", &s(tools, "FfprobePath"), false);
    check_file(&mut list, "工具 mpv", "tool-mpv", &s(tools, "MpvPath"), false);
    check_file(&mut list, "工具 Python", "tool-python", &s(tools, "PythonPath"), false);
    check_file(&mut list, "方向识别模型", "tool-orientation-model", &s(Some(settings), "OnnxModelPath"), false);
    check_file(&mut list, "ONNX 推理库", "tool-onnx-runtime", &s(Some(settings), "OnnxRuntimePath"), false);
    if let Some(inst) = settings.get("ToolInstallations").and_then(Value::as_object) {
        for (key, value) in inst {
            let Some(rec) = value.as_object() else { continue; };
            let path = rec.get("Path").and_then(Value::as_str).unwrap_or("");
            if path.trim().is_empty() { continue; }
            if !Path::new(path).is_file() {
                let seen = list.iter().any(|item| item.get("path").and_then(Value::as_str).map(|p| p.eq_ignore_ascii_case(path)).unwrap_or(false));
                if !seen {
                    list.push(json!({"label": format!("工具记录 ({key})"), "key": format!("tool-{key}"), "path": path, "isDirectory": false}));
                }
            }
        }
    }
    list
}

fn op_backup_restore(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let config_dir = PathBuf::from(full_path_windows(req_str(p, "configDir")?).ok_or_else(|| OpError::new("A", "配置目录不能为空。"))?);
        let backup_dir = PathBuf::from(full_path_windows(req_str(p, "backupDir")?).ok_or_else(|| OpError::new("A", "备份目录不能为空。"))?);
        let (restored, deleted) = restore_from_backup(&config_dir, &backup_dir)?;
        Ok(json!({"restored": restored, "deleted": deleted}))
    })())
}

fn op_backup_finalize(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let config_dir = PathBuf::from(full_path_windows(req_str(p, "configDir")?).ok_or_else(|| OpError::new("A", "配置目录不能为空。"))?);
        let settings: Value = serde_json::from_str(req_str(p, "settingsJson")?).map_err(|e| OpError::new("J", e.to_string()))?;
        let parser_options: Option<Value> = opt_str(p, "parserOptionsJson").and_then(|s| serde_json::from_str(s).ok());
        prune_backups(&config_dir.join("backups"));
        let invalid = find_invalid_paths(&settings, parser_options.as_ref());
        Ok(json!({"invalidPaths": invalid, "backupDirectory": opt_str(p, "backupDirectory")}))
    })())
}

fn op_backup_can_rollback(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let config_dir = PathBuf::from(full_path_windows(req_str(p, "configDir")?).ok_or_else(|| OpError::new("A", "配置目录不能为空。"))?);
        Ok(json!({"canRollback": find_latest_backup(&config_dir.join("backups")).is_some()}))
    })())
}

fn op_backup_rollback(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let config_dir = PathBuf::from(full_path_windows(req_str(p, "configDir")?).ok_or_else(|| OpError::new("A", "配置目录不能为空。"))?);
        let backup_dir = find_latest_backup(&config_dir.join("backups"))
            .ok_or_else(|| OpError::new("NS", "当前没有可回滚的导入前备份。"))?;
        let (restored, deleted) = restore_from_backup(&config_dir, &backup_dir)?;
        let _ = fs::remove_dir_all(&backup_dir);
        Ok(json!({
            "restoredFromDirectory": backup_dir.to_string_lossy(),
            "restoredFiles": restored,
            "deletedFiles": deleted
        }))
    })())
}

fn op_find_invalid(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let settings: Value = serde_json::from_str(req_str(p, "settingsJson")?).map_err(|e| OpError::new("J", e.to_string()))?;
        let parser_options: Option<Value> = opt_str(p, "parserOptionsJson").and_then(|s| serde_json::from_str(s).ok());
        Ok(json!({"invalidPaths": find_invalid_paths(&settings, parser_options.as_ref())}))
    })())
}

// ---------- startup task pure helpers ----------

fn xml_escape(s: &str) -> String {
    s.replace('&', "&amp;").replace('<', "&lt;").replace('>', "&gt;").replace('"', "&quot;").replace('\'', "&apos;")
}

fn build_task_name(user_id: &str) -> String {
    let mut buffer = String::new();
    for ch in user_id.chars() {
        if ch.is_control() || ch.is_whitespace() || "\\/:*?\"<>|".contains(ch) {
            buffer.push('-');
        } else {
            buffer.push(ch);
        }
    }
    let cleaned = buffer.trim_matches(|c| c == '-' || c == '.').to_string();
    let base = if cleaned.is_empty() { "current-user".to_string() } else { cleaned };
    let truncated: String = base.chars().take(64).collect();
    format!("MediaTools.WinUI.{truncated}")
}

fn op_task_name(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        Ok(json!({"value": build_task_name(req_str(p, "userId")?)}))
    })())
}

fn create_task_xml(executable: &str, arguments: &str, user_id: &str) -> OpResult<String> {
    let b = executable.as_bytes();
    let absolute = (b.len() >= 3 && b[0].is_ascii_alphabetic() && b[1] == b':' && (b[2] == b'\\' || b[2] == b'/'))
        || executable.starts_with("\\\\");
    if !absolute { return Err(OpError::new("A", "自启路径必须是绝对路径。")); }
    let working_dir = {
        let replaced = executable.replace('/', "\\");
        match replaced.rfind('\\') {
            Some(idx) => replaced[..idx].to_string(),
            None => String::new(),
        }
    };
    let xml = format!(
        "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n  <RegistrationInfo>\r\n    <Description>MediaTools · 当前用户登录后启动（普通权限）</Description>\r\n  </RegistrationInfo>\r\n  <Triggers>\r\n    <LogonTrigger>\r\n      <Enabled>true</Enabled>\r\n      <UserId>{user}</UserId>\r\n    </LogonTrigger>\r\n  </Triggers>\r\n  <Principals>\r\n    <Principal id=\"Author\">\r\n      <UserId>{user}</UserId>\r\n      <LogonType>InteractiveToken</LogonType>\r\n      <RunLevel>LeastPrivilege</RunLevel>\r\n    </Principal>\r\n  </Principals>\r\n  <Settings>\r\n    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n    <AllowHardTerminate>true</AllowHardTerminate>\r\n    <StartWhenAvailable>true</StartWhenAvailable>\r\n    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n    <IdleSettings>\r\n      <StopOnIdleEnd>false</StopOnIdleEnd>\r\n      <RestartOnIdle>false</RestartOnIdle>\r\n    </IdleSettings>\r\n    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n    <Enabled>true</Enabled>\r\n    <Hidden>false</Hidden>\r\n    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n    <WakeToRun>false</WakeToRun>\r\n    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n    <Priority>7</Priority>\r\n  </Settings>\r\n  <Actions Context=\"Author\">\r\n    <Exec>\r\n      <Command>{command}</Command>\r\n      <Arguments>{arguments}</Arguments>\r\n      <WorkingDirectory>{working}</WorkingDirectory>\r\n    </Exec>\r\n  </Actions>\r\n</Task>\r\n",
        user = xml_escape(user_id),
        command = xml_escape(executable),
        arguments = xml_escape(arguments),
        working = xml_escape(&working_dir)
    );
    Ok(xml)
}

fn op_task_xml(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let xml = create_task_xml(req_str(p, "executable")?, req_str(p, "arguments")?, req_str(p, "userId")?)?;
        Ok(json!({"xml": xml}))
    })())
}

#[derive(Default)]
struct ParsedTaskXml {
    principal_user_id: Option<String>,
    logon_trigger: bool,
    actions: Vec<(String, String)>,
}

fn parse_task_xml(xml: &str) -> OpResult<ParsedTaskXml> {
    use quick_xml::events::Event;
    let mut reader = quick_xml::Reader::from_str(xml);
    let mut buf = Vec::new();
    let mut out = ParsedTaskXml::default();
    let mut current_text = String::new();
    let mut in_principal_author = false;
    let mut current_command: Option<String> = None;
    let mut current_args: Option<String> = None;
    loop {
        match reader.read_event_into(&mut buf) {
            Ok(Event::Start(e)) => {
                let name = String::from_utf8_lossy(e.name().as_ref()).to_string();
                let local = name.rsplit(':').next().unwrap_or(&name).to_string();
                if local == "Principal" { in_principal_author = true; }
                if local == "Exec" { current_command = Some(String::new()); current_args = Some(String::new()); }
                current_text.clear();
            }
            Ok(Event::Text(e)) => {
                current_text.push_str(&String::from_utf8_lossy(e.as_ref()));
            }
            Ok(Event::End(e)) => {
                let name = String::from_utf8_lossy(e.name().as_ref()).to_string();
                let local = name.rsplit(':').next().unwrap_or(&name).to_string();
                let text = current_text.trim().to_string();
                if in_principal_author && local == "UserId" && out.principal_user_id.is_none() {
                    out.principal_user_id = Some(text.clone());
                }
                if local == "LogonTrigger" { out.logon_trigger = true; }
                if local == "Command" {
                    if let Some(cmd) = current_command.as_mut() { cmd.push_str(&text); }
                }
                if local == "Arguments" {
                    if let Some(args) = current_args.as_mut() { args.push_str(&text); }
                }
                if local == "Exec" {
                    let cmd = current_command.take().unwrap_or_default();
                    let args = current_args.take().unwrap_or_default();
                    if cmd.is_empty() { return Err(OpError::new("I", "任务计划 XML 无效：缺少执行命令。")); }
                    out.actions.push((cmd, args));
                }
                if local == "Principal" { in_principal_author = false; }
                current_text.clear();
            }
            Ok(Event::Eof) => break,
            Err(e) => return Err(OpError::new("I", format!("任务计划 XML 无效：{e}"))),
            _ => {}
        }
        buf.clear();
    }
    if out.principal_user_id.is_none() && out.actions.is_empty() {
        return Err(OpError::new("I", "任务计划 XML 无效。"));
    }
    Ok(out)
}

fn expand_env_vars(input: &str) -> String {
    let chars: Vec<char> = input.chars().collect();
    let mut out = String::new();
    let mut i = 0;
    while i < chars.len() {
        if chars[i] == '%' {
            if let Some(rel) = chars[i + 1..].iter().position(|c| *c == '%') {
                let name: String = chars[i + 1..i + 1 + rel].iter().collect();
                if let Ok(value) = std::env::var(&name) {
                    out.push_str(&value);
                    i = i + 2 + rel;
                    continue;
                }
            }
        }
        out.push(chars[i]);
        i += 1;
    }
    out
}

fn strip_quotes(s: &str) -> String {
    let t = s.trim();
    if t.len() >= 2 && t.starts_with('"') && t.ends_with('"') {
        t[1..t.len() - 1].to_string()
    } else {
        t.to_string()
    }
}

fn validate_legacy_task_inner(xml: &str, user: Option<&str>, sid: Option<&str>) -> OpResult<bool> {
    let parsed = parse_task_xml(xml)?;
    let task_user = parsed.principal_user_id.unwrap_or_default();
    let task_user = task_user.trim();
    let user_ok = user.map(|u| task_user.eq_ignore_ascii_case(u.trim())).unwrap_or(false);
    let sid_ok = sid.map(|s| !s.trim().is_empty() && task_user.eq_ignore_ascii_case(s.trim())).unwrap_or(false);
    if !(user_ok || sid_ok) || !parsed.logon_trigger {
        return Err(OpError::new("I", "旧任务不是当前用户登录任务，拒绝交接。"));
    }
    if parsed.actions.len() != 1 {
        return Err(OpError::new("I", "旧任务含额外动作，拒绝自动交接。"));
    }
    let (command, arguments) = &parsed.actions[0];
    let reconstructed = format!("\"{}\" {}", command.trim_matches('"'), arguments);
    if !is_legacy_command_inner(&reconstructed) {
        return Err(OpError::new("I", "旧任务目标不是已知旧宿主，未改动注册项。"));
    }
    Ok(true)
}

fn op_validate_legacy_task(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let xml = req_str(p, "xml")?;
        let valid = validate_legacy_task_inner(xml, opt_str(p, "userId"), opt_str(p, "sid"))?;
        Ok(json!({"valid": valid}))
    })())
}

fn op_task_matches(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        let xml = req_str(p, "xml")?;
        let user_id = req_str(p, "userId")?;
        let sid = opt_str(p, "sid").unwrap_or("");
        let expected_exe = req_str(p, "executable")?;
        let parsed = parse_task_xml(xml)?;
        let principal = parsed.principal_user_id.unwrap_or_default();
        let principal_trim = principal.trim();
        let principal_ok = principal_trim.eq_ignore_ascii_case(user_id.trim())
            || (!sid.trim().is_empty() && principal_trim.eq_ignore_ascii_case(sid.trim()));
        if !principal_ok || !parsed.logon_trigger || parsed.actions.len() != 1 {
            return Ok(json!({"matches": false}));
        }
        let (command, _arguments) = &parsed.actions[0];
        let actual = expand_env_vars(&strip_quotes(command));
        let expected = expand_env_vars(&strip_quotes(expected_exe));
        let actual_name = windows_file_name(&actual).to_lowercase();
        let expected_name = windows_file_name(&expected).to_lowercase();
        let matches = actual.eq_ignore_ascii_case(&expected)
            || (actual_name == expected_name && actual.to_lowercase().contains("mediatools"));
        Ok(json!({"matches": matches}))
    })())
}

fn is_legacy_command_inner(command: &str) -> bool {
    let expanded = expand_env_vars(command).trim().to_string();
    if expanded.is_empty() { return false; }
    let (exe, args) = if expanded.starts_with('"') {
        let Some(end) = expanded[1..].find('"') else { return false; };
        let exe = &expanded[1..1 + end];
        let rest = expanded[1 + end + 1..].trim();
        (exe.to_string(), rest.to_string())
    } else if let Some(idx) = expanded.find(' ') {
        (expanded[..idx].to_string(), expanded[idx + 1..].trim().to_string())
    } else {
        (expanded.clone(), String::new())
    };
    let exe = exe.trim();
    let bytes = exe.as_bytes();
    let fully_qualified = (bytes.len() >= 3 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':' && (bytes[2] == b'\\' || bytes[2] == b'/'))
        || exe.starts_with("\\\\");
    if !fully_qualified { return false; }
    let file_name = windows_file_name(exe);
    if !file_name.eq_ignore_ascii_case("素材工作台.exe") { return false; }
    let args = args.trim().trim_matches('"').trim();
    args.is_empty() || args.eq_ignore_ascii_case("--minimized")
}

fn op_is_legacy_command(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    wrap((|| {
        let p = payload_obj(&payload)?;
        Ok(json!({"value": is_legacy_command_inner(req_str(p, "command")?)}))
    })())
}
