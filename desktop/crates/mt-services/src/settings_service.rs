use mt_backend::{Backend, BackendExt as _, CallControl};
use mt_contract::error::split_settings_error;
use mt_contract::format::FormatPreferences;

fn settings_err_message(err: &mt_backend::BackendError) -> String {
    let raw = err.to_string();
    if let Some((_, msg)) = split_settings_error(&raw) {
        return msg.to_string();
    }
    if let Some((_, rest)) = raw.split_once("：")
        && let Some((_, msg)) = split_settings_error(rest)
    {
        return msg.to_string();
    }
    raw
}
use mt_contract::settings::{
    IngestTemplateResolve, IngestTemplateResolveRequest, InvalidPathItem,
    SettingsBackupApplyImport, SettingsBackupApplyImportRequest, SettingsBackupCanRollback,
    SettingsBackupExport, SettingsBackupExportRequest, SettingsBackupFinalizeImport,
    SettingsBackupFinalizeImportRequest, SettingsBackupPrepareImport,
    SettingsBackupPrepareImportRequest, SettingsBackupRollback, SettingsConfigDirRequest,
    SettingsNormalize, SettingsNormalizeRequest, SettingsStartupBuildTaskName,
    SettingsStartupBuildTaskNameRequest, SettingsStartupCreateTaskXml,
    SettingsStartupCreateTaskXmlRequest, SettingsStoreCommit, SettingsStoreCommitRequest,
    SettingsStoreRead, SettingsStoreReadRequest, SortStateTryNormalizeFolderName,
    SortStateTryNormalizeFolderNameRequest,
};
use mt_platform::PlatformBundle;
use serde_json::{Value, json};
use std::path::Path;
use std::sync::{Arc, Mutex};

const PARSER_AUTH_ENTROPY: &[u8] = b"MediaTools.AssetParser.Auth.v1";

fn default_accent_hex() -> String {
    format!("{}0067C0", '#')
}

/// 构造对齐旧版 `WinUiSettings.cs` 的完整 PascalCase 默认设置 JSON。
pub fn default_settings_value() -> Value {
    json!({
        "Version": 1,
        "ThemeMode": "System",
        "FollowAccentColor": true,
        "CustomAccentColor": default_accent_hex(),
        "UiFontFamily": "",
        "GpuAccelerationEnabled": true,
        "OnnxModelPath": "",
        "OnnxRuntimePath": "",
        "ToolInstallations": {},
        "SorterOpenOutputFolder": true,
        "IngestOpenOutputFolder": true,
        "IngestCopyXml": false,
        "IngestCopyAndSort": true,
        "Startup": {
            "StartWithWindows": false,
            "StartMinimized": false,
            "MinimizeToTrayOnClose": true
        },
        "Tools": {
            "PythonPath": "",
            "FfprobePath": "",
            "FfmpegPath": "",
            "MpvPath": "",
            "ParseVideoPath": ""
        },
        "Sorter": {
            "LastRoot": "",
            "LastManifestPath": "",
            "OrientationMode": 0,
            "SortByOrientation": false,
            "DryRun": false,
            "FixWrongRotation": false,
            "FfprobePath": "",
            "GroupMode": 0,
            "Workers": 32,
            "AccurateSamples": 5,
            "OnnxModelPath": "",
            "FfmpegPath": "",
            "EnableDirectMl": true,
            "DeleteOriginalsAfterVerify": false,
            "HorizontalFolderName": "横版素材",
            "VerticalFolderName": "竖版素材"
        },
        "Resolve": {
            "DraftRoot": "",
            "TimecodeMode": 0,
            "OutputDirectory": "",
            "OpenOutputAfterConvert": true
        },
        "Shell": {
            "LastPage": "home",
            "Width": 1180.0,
            "Height": 800.0,
            "Maximized": false,
            "NarrowPaneOpen": false
        },
        "Workspace": {
            "DraftRoot": "",
            "IngestDestinationRoot": "",
            "IngestPathTemplate": "{年份}{月份}\\{年份}{月份}{日期}",
            "LastSelectedDraft": "",
            "LutPath": "",
            "LutFolder": "",
            "ReferencePath": "",
            "FavoriteLuts": [],
            "RecentLuts": []
        },
        "Updates": {
            "AutoCheckUpdates": true,
            "AutoInstallUpdates": false,
            "CheckIntervalHours": 6,
            "Channel": "Stable",
            "SkippedVersion": ""
        },
        "FormatConvert": {
            "OutputDirectory": "",
            "OpenOutputFolderAfterConvert": true,
            "PreferredAudioTarget": "",
            "PreferredVideoTarget": "",
            "PreferredImageTarget": "",
            "PreferredEncryptedTarget": "restore"
        },
        "Watermark": {
            "ActivePresetId": "00000000-0000-0000-0000-000000000000",
            "Presets": [],
            "UseCustomOutputDirectory": false,
            "CustomOutputDirectory": "",
            "OutputFormat": 0,
            "JpegQuality": 95,
            "KeepMetadata": true,
            "OpenOutputAfterExport": true
        },
        "AiAccess": {
            "Enabled": false
        }
    })
}

/// 以 `serde_json::Value` 为底的设置文档，确保读到不认识的顶层/子段字段原样保留。
#[derive(Debug, Clone)]
pub struct SettingsDocument {
    raw: Value,
    // 三方合并的基准跟随编辑快照，避免其它页面的提交被旧快照覆盖。
    baseline_json: Arc<str>,
}

impl Default for SettingsDocument {
    fn default() -> Self {
        Self::snapshot_of(default_settings_value())
    }
}

impl SettingsDocument {
    fn snapshot_of(raw: Value) -> Self {
        Self {
            baseline_json: raw.to_string().into(),
            raw,
        }
    }

    pub fn from_json_str(json_str: &str) -> Result<Self, String> {
        let mut raw: Value =
            serde_json::from_str(json_str).map_err(|e| format!("设置 JSON 解析失败：{e}"))?;
        if !raw.is_object() {
            return Err("设置文件根节点必须是 JSON 对象".to_string());
        }
        fill_missing_defaults(&mut raw, &default_settings_value());
        Ok(Self::snapshot_of(raw))
    }

    pub fn to_json_string(&self) -> String {
        serde_json::to_string_pretty(&self.raw).unwrap_or_else(|_| "{}".to_string())
    }

    pub fn raw(&self) -> &Value {
        &self.raw
    }

    pub fn raw_mut(&mut self) -> &mut Value {
        &mut self.raw
    }

    fn get_str(&self, path: &[&str], fallback: &str) -> String {
        let mut cur = &self.raw;
        for &k in path {
            let Some(next) = cur.get(k) else {
                return fallback.to_string();
            };
            cur = next;
        }
        cur.as_str().unwrap_or(fallback).to_string()
    }

    fn get_bool(&self, path: &[&str], fallback: bool) -> bool {
        let mut cur = &self.raw;
        for &k in path {
            let Some(next) = cur.get(k) else {
                return fallback;
            };
            cur = next;
        }
        cur.as_bool().unwrap_or(fallback)
    }

    fn get_i64(&self, path: &[&str], fallback: i64) -> i64 {
        let mut cur = &self.raw;
        for &k in path {
            let Some(next) = cur.get(k) else {
                return fallback;
            };
            cur = next;
        }
        cur.as_i64().unwrap_or(fallback)
    }

    fn set_val(&mut self, path: &[&str], val: Value) {
        if path.is_empty() {
            return;
        }
        let mut cur = &mut self.raw;
        for &k in &path[..path.len() - 1] {
            if !cur.get(k).is_some_and(Value::is_object) {
                if let Some(obj) = cur.as_object_mut() {
                    obj.insert(k.to_string(), json!({}));
                } else {
                    return;
                }
            }
            let Some(next) = cur.get_mut(k) else {
                return;
            };
            cur = next;
        }
        if let Some(obj) = cur.as_object_mut() {
            obj.insert(path[path.len() - 1].to_string(), val);
        }
    }

    pub fn theme_mode(&self) -> String {
        self.get_str(&["ThemeMode"], "System")
    }
    pub fn set_theme_mode(&mut self, mode: &str) {
        self.set_val(&["ThemeMode"], json!(mode));
    }

    pub fn follow_accent_color(&self) -> bool {
        self.get_bool(&["FollowAccentColor"], true)
    }
    pub fn set_follow_accent_color(&mut self, v: bool) {
        self.set_val(&["FollowAccentColor"], json!(v));
    }

    pub fn custom_accent_color(&self) -> String {
        self.get_str(&["CustomAccentColor"], &default_accent_hex())
    }
    pub fn set_custom_accent_color(&mut self, hex: &str) {
        self.set_val(&["CustomAccentColor"], json!(hex));
    }

    pub fn ui_font_family(&self) -> String {
        self.get_str(&["UiFontFamily"], "")
    }
    pub fn set_ui_font_family(&mut self, font: &str) {
        self.set_val(&["UiFontFamily"], json!(font));
    }

    pub fn gpu_acceleration_enabled(&self) -> bool {
        self.get_bool(&["GpuAccelerationEnabled"], true)
    }
    pub fn set_gpu_acceleration_enabled(&mut self, v: bool) {
        self.set_val(&["GpuAccelerationEnabled"], json!(v));
    }

    pub fn start_with_windows(&self) -> bool {
        self.get_bool(&["Startup", "StartWithWindows"], false)
    }
    pub fn set_start_with_windows(&mut self, v: bool) {
        self.set_val(&["Startup", "StartWithWindows"], json!(v));
    }

    pub fn start_minimized(&self) -> bool {
        self.get_bool(&["Startup", "StartMinimized"], false)
    }
    pub fn set_start_minimized(&mut self, v: bool) {
        self.set_val(&["Startup", "StartMinimized"], json!(v));
    }

    pub fn minimize_to_tray_on_close(&self) -> bool {
        self.get_bool(&["Startup", "MinimizeToTrayOnClose"], true)
    }
    pub fn set_minimize_to_tray_on_close(&mut self, v: bool) {
        self.set_val(&["Startup", "MinimizeToTrayOnClose"], json!(v));
    }

    pub fn auto_check_updates(&self) -> bool {
        self.get_bool(&["Updates", "AutoCheckUpdates"], true)
    }
    pub fn set_auto_check_updates(&mut self, v: bool) {
        self.set_val(&["Updates", "AutoCheckUpdates"], json!(v));
    }

    pub fn auto_install_updates(&self) -> bool {
        self.get_bool(&["Updates", "AutoInstallUpdates"], false)
    }
    pub fn set_auto_install_updates(&mut self, v: bool) {
        self.set_val(&["Updates", "AutoInstallUpdates"], json!(v));
    }

    pub fn update_check_interval_hours(&self) -> i32 {
        self.get_i64(&["Updates", "CheckIntervalHours"], 6)
            .clamp(1, 168) as i32
    }
    pub fn set_update_check_interval_hours(&mut self, hours: i32) {
        self.set_val(
            &["Updates", "CheckIntervalHours"],
            json!(hours.clamp(1, 168)),
        );
    }

    pub fn update_channel(&self) -> String {
        self.get_str(&["Updates", "Channel"], "Stable")
    }
    pub fn set_update_channel(&mut self, channel: &str) {
        self.set_val(&["Updates", "Channel"], json!(channel));
    }

    pub fn skipped_version(&self) -> String {
        self.get_str(&["Updates", "SkippedVersion"], "")
    }
    pub fn set_skipped_version(&mut self, ver: &str) {
        self.set_val(&["Updates", "SkippedVersion"], json!(ver));
    }

    pub fn ai_access_enabled(&self) -> bool {
        self.get_bool(&["AiAccess", "Enabled"], false)
    }
    pub fn set_ai_access_enabled(&mut self, v: bool) {
        self.set_val(&["AiAccess", "Enabled"], json!(v));
    }

    pub fn ingest_root(&self) -> String {
        self.get_str(&["Workspace", "IngestDestinationRoot"], "")
    }
    pub fn set_ingest_root(&mut self, v: &str) {
        self.set_val(&["Workspace", "IngestDestinationRoot"], json!(v));
    }

    pub fn ingest_template(&self) -> String {
        self.get_str(
            &["Workspace", "IngestPathTemplate"],
            "{年份}{月份}\\{年份}{月份}{日期}",
        )
    }
    pub fn set_ingest_template(&mut self, v: &str) {
        self.set_val(&["Workspace", "IngestPathTemplate"], json!(v));
    }

    pub fn draft_root(&self) -> String {
        self.get_str(&["Workspace", "DraftRoot"], "")
    }
    pub fn set_draft_root(&mut self, v: &str) {
        self.set_val(&["Workspace", "DraftRoot"], json!(v));
        if v.is_empty() {
            self.set_val(&["Workspace", "LastSelectedDraft"], json!(""));
        }
    }

    pub fn lut_folder(&self) -> String {
        self.get_str(&["Workspace", "LutFolder"], "")
    }
    pub fn set_lut_folder(&mut self, v: &str) {
        self.set_val(&["Workspace", "LutFolder"], json!(v));
    }

    pub fn sorter_last_root(&self) -> String {
        self.get_str(&["Sorter", "LastRoot"], "")
    }
    pub fn set_sorter_last_root(&mut self, v: &str) {
        self.set_val(&["Sorter", "LastRoot"], json!(v));
    }

    pub fn horizontal_folder_name(&self) -> String {
        self.get_str(&["Sorter", "HorizontalFolderName"], "横版素材")
    }
    pub fn set_horizontal_folder_name(&mut self, v: &str) {
        self.set_val(&["Sorter", "HorizontalFolderName"], json!(v));
    }

    pub fn vertical_folder_name(&self) -> String {
        self.get_str(&["Sorter", "VerticalFolderName"], "竖版素材")
    }
    pub fn set_vertical_folder_name(&mut self, v: &str) {
        self.set_val(&["Sorter", "VerticalFolderName"], json!(v));
    }

    pub fn format_output_dir(&self) -> String {
        self.get_str(&["FormatConvert", "OutputDirectory"], "")
    }
    pub fn set_format_output_dir(&mut self, v: &str) {
        self.set_val(&["FormatConvert", "OutputDirectory"], json!(v));
    }

    pub fn format_open_after(&self) -> bool {
        self.get_bool(&["FormatConvert", "OpenOutputFolderAfterConvert"], true)
    }
    pub fn set_format_open_after(&mut self, v: bool) {
        self.set_val(&["FormatConvert", "OpenOutputFolderAfterConvert"], json!(v));
    }

    pub fn format_preferences(&self) -> FormatPreferences {
        let non_empty = |s: String| if s.trim().is_empty() { None } else { Some(s) };
        FormatPreferences {
            audio_target_id: non_empty(
                self.get_str(&["FormatConvert", "PreferredAudioTarget"], ""),
            ),
            video_target_id: non_empty(
                self.get_str(&["FormatConvert", "PreferredVideoTarget"], ""),
            ),
            image_target_id: non_empty(
                self.get_str(&["FormatConvert", "PreferredImageTarget"], ""),
            ),
        }
    }

    pub fn format_preferred_encrypted(&self) -> String {
        let s = self.get_str(&["FormatConvert", "PreferredEncryptedTarget"], "restore");
        if s.trim().is_empty() {
            "restore".to_string()
        } else {
            s
        }
    }

    pub fn set_format_preferred_target(&mut self, key: &str, val: &str) {
        self.set_val(&["FormatConvert", key], json!(val));
    }

    pub fn tool_path(&self, tool_id: &str) -> String {
        match tool_id {
            "ffmpeg" => self.get_str(&["Tools", "FfmpegPath"], ""),
            "ffprobe" => self.get_str(&["Tools", "FfprobePath"], ""),
            "mpv" => {
                let direct = self.get_str(&["Tools", "MpvPath"], "");
                if !direct.is_empty() {
                    direct
                } else {
                    self.get_str(&["ToolInstallations", "mpv", "Path"], "")
                }
            }
            "parse-video" => self.get_str(&["Tools", "ParseVideoPath"], ""),
            "orientation-model" => self.get_str(&["OnnxModelPath"], ""),
            "onnx-runtime" => self.get_str(&["OnnxRuntimePath"], ""),
            _ => self.get_str(&["ToolInstallations", tool_id, "Path"], ""),
        }
    }

    pub fn set_tool_path(&mut self, tool_id: &str, path: &str, version: &str) {
        match tool_id {
            "ffmpeg" => self.set_val(&["Tools", "FfmpegPath"], json!(path)),
            "ffprobe" => self.set_val(&["Tools", "FfprobePath"], json!(path)),
            "mpv" => self.set_val(&["Tools", "MpvPath"], json!(path)),
            "parse-video" => self.set_val(&["Tools", "ParseVideoPath"], json!(path)),
            "orientation-model" => self.set_val(&["OnnxModelPath"], json!(path)),
            "onnx-runtime" => self.set_val(&["OnnxRuntimePath"], json!(path)),
            _ => {}
        }
        self.set_val(&["ToolInstallations", tool_id, "Path"], json!(path));
        self.set_val(&["ToolInstallations", tool_id, "Version"], json!(version));
        self.set_val(
            &["ToolInstallations", tool_id, "VerifiedAt"],
            json!(crate::format_convert::now_iso8601_utc8()),
        );
    }

    pub fn last_page(&self) -> String {
        self.get_str(&["Shell", "LastPage"], "home")
    }
    pub fn set_last_page(&mut self, page_key: &str) {
        self.set_val(&["Shell", "LastPage"], json!(page_key));
    }
}

fn fill_missing_defaults(target: &mut Value, defaults: &Value) {
    if let (Some(t_obj), Some(d_obj)) = (target.as_object_mut(), defaults.as_object()) {
        for (k, dv) in d_obj {
            match t_obj.get_mut(k) {
                Some(tv) => fill_missing_defaults(tv, dv),
                None => {
                    t_obj.insert(k.clone(), dv.clone());
                }
            }
        }
    }
}

#[derive(Debug, Clone, Default)]
pub struct ParserThumbCacheUsage {
    pub file_count: usize,
    pub total_bytes: u64,
}

#[derive(Debug, Clone)]
pub struct BackupExportSummary {
    pub output_path: String,
    pub contains_credentials: bool,
    pub warning: Option<String>,
}

#[derive(Debug, Clone)]
pub struct BackupImportPreview {
    pub kind: String,
    pub source_format: String,
    pub settings_json: String,
    pub boss_key_json: Option<String>,
    pub photo_layout_json: Option<String>,
    pub parser_options_json: Option<String>,
    pub login_state_json: Option<String>,
    pub warning: Option<String>,
}

#[derive(Debug, Clone)]
pub struct BackupRollbackSummary {
    pub restored_from: String,
    pub restored_files: i64,
    pub deleted_files: i64,
}

struct SettingsInner {
    current: SettingsDocument,
    read_only_error: Option<String>,
    first_launch_backup_path: Option<String>,
}

pub struct SettingsService {
    backend: Arc<dyn Backend>,
    platform: PlatformBundle,
    state: Mutex<SettingsInner>,
}

impl SettingsService {
    pub fn new(backend: Arc<dyn Backend>, platform: PlatformBundle) -> Self {
        Self {
            backend,
            platform,
            state: Mutex::new(SettingsInner {
                current: SettingsDocument::default(),
                read_only_error: None,
                first_launch_backup_path: None,
            }),
        }
    }

    /// 首次启动 GPUI 前先备份既有 `settings.json`（PLAN §7.2），再通过 `settings.store.read` 加载并保留未知字段。
    pub fn load_on_startup(&self) -> SettingsDocument {
        let settings_path = &self.platform.paths.settings_file;
        let mut inner = match self.state.lock() {
            Ok(g) => g,
            Err(_) => return SettingsDocument::default(),
        };
        let backup_path = self.ensure_first_gpui_backup(settings_path);

        let path_str = settings_path.to_string_lossy().into_owned();
        let read_res = self.backend.call::<SettingsStoreRead>(
            &SettingsStoreReadRequest { path: path_str },
            &CallControl::new(),
        );

        inner.first_launch_backup_path = backup_path;

        match read_res {
            Ok(resp) if resp.exists => {
                match self.load_existing(resp.json.as_deref()) {
                    Ok(doc) => {
                        inner.current = doc;
                        inner.read_only_error = inner
                            .first_launch_backup_path
                            .is_none()
                            .then(|| "首次启动备份失败，请检查备份目录权限与空间".to_string());
                    }
                    Err(err) => inner.read_only_error = Some(err),
                }
                inner.current.clone()
            }
            Ok(_) => {
                // 首次无配置文件，正常使用默认配置且保持可写
                inner.current = SettingsDocument::default();
                inner.read_only_error = None;
                inner.current.clone()
            }
            Err(err) => {
                inner.read_only_error = Some(settings_err_message(&err));
                inner.current.clone()
            }
        }
    }

    fn load_existing(&self, json: Option<&str>) -> Result<SettingsDocument, String> {
        // 与 settings.store.commit 读取磁盘最新值的顺序一致，先补默认值再规范化。
        let filled = SettingsDocument::from_json_str(json.ok_or("设置文件内容为空")?)?;
        let normalized = self
            .backend
            .call::<SettingsNormalize>(
                &SettingsNormalizeRequest {
                    json: filled.to_json_string(),
                },
                &CallControl::new(),
            )
            .map_err(|err| settings_err_message(&err))?;
        SettingsDocument::from_json_str(&normalized.json)
    }

    fn ensure_first_gpui_backup(&self, settings_path: &Path) -> Option<String> {
        if !settings_path.is_file() {
            return None;
        }
        let backups_dir = self.platform.paths.backups_dir();
        if let Ok(entries) = std::fs::read_dir(&backups_dir) {
            for e in entries.flatten() {
                let name = e.file_name().to_string_lossy().into_owned();
                if name.starts_with("settings.before-gpui-")
                    && name.ends_with(".json")
                    && e.path().is_file()
                {
                    return Some(e.path().to_string_lossy().into_owned());
                }
            }
        }
        if std::fs::create_dir_all(&backups_dir).is_err() {
            return None;
        }
        let stamp = crate::format_convert::now_iso8601_utc8()
            .replace(':', "")
            .replace('+', "_");
        let dest = backups_dir.join(format!("settings.before-gpui-{stamp}.json"));
        let staging = dest.with_extension(format!("{}.tmp", uuid::Uuid::new_v4()));
        if std::fs::copy(settings_path, &staging)
            .and_then(|_| std::fs::rename(&staging, &dest))
            .is_err()
        {
            let _ = std::fs::remove_file(staging);
            return None;
        }
        Some(dest.to_string_lossy().into_owned())
    }

    pub fn snapshot(&self) -> SettingsDocument {
        self.state
            .lock()
            .map(|g| g.current.clone())
            .unwrap_or_default()
    }

    pub fn read_only_error(&self) -> Option<String> {
        self.state
            .lock()
            .ok()
            .and_then(|g| g.read_only_error.clone())
    }

    pub fn first_launch_backup_path(&self) -> Option<String> {
        self.state
            .lock()
            .ok()
            .and_then(|g| g.first_launch_backup_path.clone())
    }

    /// 原子三方合并落盘（保留未知字段；读失败进入只读模式后拒绝覆盖坏文件）。
    pub fn commit(&self, candidate: SettingsDocument) -> Result<SettingsDocument, String> {
        // 串行发布落盘结果，防止较早完成的写入晚回填，覆盖较新的内存状态。
        let mut inner = self
            .state
            .lock()
            .map_err(|_| "设置服务状态锁异常".to_string())?;
        if let Some(err) = &inner.read_only_error {
            return Err(format!(
                "当前处于只读保护模式（{err}），已阻止写回以防覆盖原文件。"
            ));
        }

        let default_json =
            serde_json::to_string(&default_settings_value()).unwrap_or_else(|_| "{}".to_string());
        let resp = self
            .backend
            .call::<SettingsStoreCommit>(
                &SettingsStoreCommitRequest {
                    path: self
                        .platform
                        .paths
                        .settings_file
                        .to_string_lossy()
                        .into_owned(),
                    candidate_json: candidate.to_json_string(),
                    baseline_json: Some(candidate.baseline_json.to_string()),
                    default_json,
                },
                &CallControl::new(),
            )
            .map_err(|e| settings_err_message(&e))?;

        let saved_doc = SettingsDocument::from_json_str(&resp.json)?;
        inner.current = saved_doc.clone();
        Ok(saved_doc)
    }

    pub fn validate_ingest_template(&self, root: &str, template: &str) -> Result<String, String> {
        let effective_root = if root.trim().is_empty() {
            "D:\\MediaIngest"
        } else {
            root.trim()
        };
        self.backend
            .call::<IngestTemplateResolve>(
                &IngestTemplateResolveRequest {
                    root: effective_root.to_string(),
                    template: template.to_string(),
                    year: 26,
                    month: 12,
                    day: 31,
                    project: "商业项目".to_string(),
                },
                &CallControl::new(),
            )
            .map(|r| r.path)
            .map_err(|e| e.to_string())
    }

    pub fn validate_folder_name(&self, name: &str) -> Result<String, String> {
        let resp = self
            .backend
            .call::<SortStateTryNormalizeFolderName>(
                &SortStateTryNormalizeFolderNameRequest {
                    batch_name_or_path: Some(name.to_string()),
                },
                &CallControl::new(),
            )
            .map_err(|e| e.to_string())?;
        if resp.ok {
            Ok(resp.normalized)
        } else {
            Err(if resp.error.is_empty() {
                "文件夹名称不合法".to_string()
            } else {
                resp.error
            })
        }
    }

    pub fn sync_startup_task(&self, enable: bool) -> Result<(), String> {
        if self.platform.paths.is_isolated() {
            return Err("测试隔离模式下禁止修改系统开机自启。".to_string());
        }
        let user_id = self.platform.startup.current_user_id();
        let task_name = self
            .backend
            .call::<SettingsStartupBuildTaskName>(
                &SettingsStartupBuildTaskNameRequest {
                    user_id: user_id.clone(),
                },
                &CallControl::new(),
            )
            .map_err(|e| settings_err_message(&e))?
            .value;

        if enable {
            let exe = std::env::current_exe()
                .map_err(|e| format!("无法获取当前程序路径：{e}"))?
                .to_string_lossy()
                .into_owned();
            let xml = self
                .backend
                .call::<SettingsStartupCreateTaskXml>(
                    &SettingsStartupCreateTaskXmlRequest {
                        executable: exe,
                        arguments: "--startup".to_string(),
                        user_id,
                    },
                    &CallControl::new(),
                )
                .map_err(|e| settings_err_message(&e))?
                .xml;
            self.platform.startup.register_task(&task_name, &xml)
        } else {
            self.platform.startup.disable_task(&task_name)
        }
    }

    pub fn export_backup(
        &self,
        output_path: &Path,
        app_version: &str,
    ) -> Result<BackupExportSummary, String> {
        let doc = self.snapshot();
        let (login_state_json, login_warning) = self.read_dpapi_login_state();
        let resp = self
            .backend
            .call::<SettingsBackupExport>(
                &SettingsBackupExportRequest {
                    config_dir: self
                        .platform
                        .paths
                        .config_dir()
                        .to_string_lossy()
                        .into_owned(),
                    output_path: output_path.to_string_lossy().into_owned(),
                    settings_json: doc.to_json_string(),
                    app_version: Some(app_version.to_string()),
                    login_state_json,
                    login_warning,
                },
                &CallControl::new(),
            )
            .map_err(|e| settings_err_message(&e))?;
        Ok(BackupExportSummary {
            output_path: resp.output_path,
            contains_credentials: resp.contains_credentials,
            warning: resp.warning,
        })
    }

    pub fn prepare_import(&self, input_path: &Path) -> Result<BackupImportPreview, String> {
        let resp = self
            .backend
            .call::<SettingsBackupPrepareImport>(
                &SettingsBackupPrepareImportRequest {
                    input_path: input_path.to_string_lossy().into_owned(),
                },
                &CallControl::new(),
            )
            .map_err(|e| settings_err_message(&e))?;
        Ok(BackupImportPreview {
            kind: resp.kind,
            source_format: resp.source_format,
            settings_json: resp.settings_json,
            boss_key_json: resp.boss_key_json,
            photo_layout_json: resp.photo_layout_json,
            parser_options_json: resp.parser_options_json,
            login_state_json: resp.login_state_json,
            warning: resp.warning,
        })
    }

    pub fn apply_import(
        &self,
        preview: &BackupImportPreview,
    ) -> Result<(SettingsDocument, Vec<InvalidPathItem>), String> {
        let config_dir = self
            .platform
            .paths
            .config_dir()
            .to_string_lossy()
            .into_owned();
        let applied = self
            .backend
            .call::<SettingsBackupApplyImport>(
                &SettingsBackupApplyImportRequest {
                    config_dir: config_dir.clone(),
                    settings_json: preview.settings_json.clone(),
                    kind: Some(preview.kind.clone()),
                    boss_key_json: preview.boss_key_json.clone(),
                    photo_layout_json: preview.photo_layout_json.clone(),
                    parser_options_json: preview.parser_options_json.clone(),
                },
                &CallControl::new(),
            )
            .map_err(|e| settings_err_message(&e))?;

        if let Some(login_json) = &preview.login_state_json {
            let _ = self.write_dpapi_login_state(login_json);
        }

        let finalized = self
            .backend
            .call::<SettingsBackupFinalizeImport>(
                &SettingsBackupFinalizeImportRequest {
                    config_dir,
                    settings_json: preview.settings_json.clone(),
                    parser_options_json: preview.parser_options_json.clone(),
                    backup_directory: Some(applied.backup_directory),
                },
                &CallControl::new(),
            )
            .map_err(|e| settings_err_message(&e))?;

        let reloaded = self.load_on_startup();
        Ok((reloaded, finalized.invalid_paths))
    }

    pub fn can_rollback(&self) -> bool {
        self.backend
            .call::<SettingsBackupCanRollback>(
                &SettingsConfigDirRequest {
                    config_dir: self
                        .platform
                        .paths
                        .config_dir()
                        .to_string_lossy()
                        .into_owned(),
                },
                &CallControl::new(),
            )
            .map(|r| r.can_rollback)
            .unwrap_or(false)
    }

    pub fn rollback_last_import(
        &self,
    ) -> Result<(SettingsDocument, BackupRollbackSummary), String> {
        let resp = self
            .backend
            .call::<SettingsBackupRollback>(
                &SettingsConfigDirRequest {
                    config_dir: self
                        .platform
                        .paths
                        .config_dir()
                        .to_string_lossy()
                        .into_owned(),
                },
                &CallControl::new(),
            )
            .map_err(|e| settings_err_message(&e))?;
        let reloaded = self.load_on_startup();
        Ok((
            reloaded,
            BackupRollbackSummary {
                restored_from: resp.restored_from_directory,
                restored_files: resp.restored_files,
                deleted_files: resp.deleted_files,
            },
        ))
    }

    pub fn parser_thumb_cache_usage(&self) -> ParserThumbCacheUsage {
        let dir = self.platform.paths.parser_thumbnails_dir();
        let Ok(entries) = std::fs::read_dir(dir) else {
            return ParserThumbCacheUsage::default();
        };
        let mut usage = ParserThumbCacheUsage::default();
        for entry in entries.flatten() {
            if let Ok(meta) = entry.metadata()
                && meta.is_file()
            {
                usage.file_count += 1;
                usage.total_bytes = usage.total_bytes.saturating_add(meta.len());
            }
        }
        usage
    }

    pub fn clear_parser_thumb_cache(&self) -> (usize, u64, usize) {
        let dir = self.platform.paths.parser_thumbnails_dir();
        let Ok(entries) = std::fs::read_dir(dir) else {
            return (0, 0, 0);
        };
        let mut deleted = 0usize;
        let mut freed = 0u64;
        let mut failed = 0usize;
        for entry in entries.flatten() {
            let path = entry.path();
            if let Ok(meta) = entry.metadata()
                && meta.is_file()
            {
                let len = meta.len();
                if std::fs::remove_file(&path).is_ok() {
                    deleted += 1;
                    freed = freed.saturating_add(len);
                } else {
                    failed += 1;
                }
            }
        }
        (deleted, freed, failed)
    }

    pub fn has_saved_parser_account(&self) -> bool {
        self.platform.paths.parser_auth_dpapi_file().is_file()
    }

    fn read_dpapi_login_state(&self) -> (Option<String>, Option<String>) {
        let auth_file = self.platform.paths.parser_auth_dpapi_file();
        if !auth_file.is_file() {
            return (None, None);
        }
        match std::fs::read(&auth_file) {
            Ok(cipher) => match self.platform.dpapi.unprotect(&cipher, PARSER_AUTH_ENTROPY) {
                Ok(plain) => match String::from_utf8(plain) {
                    Ok(text) => (Some(text), None),
                    Err(_) => (None, Some("解析账号凭据解码失败，已跳过凭据导出。".into())),
                },
                Err(e) => (
                    None,
                    Some(format!("解密解析账号失败（{e}），已跳过凭据导出。")),
                ),
            },
            Err(e) => (None, Some(format!("读取解析账号文件失败：{e}"))),
        }
    }

    fn write_dpapi_login_state(&self, json_text: &str) -> Result<(), String> {
        let auth_file = self.platform.paths.parser_auth_dpapi_file();
        if let Some(parent) = auth_file.parent() {
            let _ = std::fs::create_dir_all(parent);
        }
        let cipher = self
            .platform
            .dpapi
            .protect(json_text.as_bytes(), PARSER_AUTH_ENTROPY)?;
        std::fs::write(&auth_file, cipher).map_err(|e| format!("写入凭据文件失败：{e}"))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use mt_backend::FakeBackend;

    #[test]
    fn settings_document_preserves_unknown_fields() {
        let raw = r#"{"Version":1,"ThemeMode":"Dark","FutureExperimentalKey":{"keep":99}}"#;
        let mut doc = SettingsDocument::from_json_str(raw).expect("parse");
        assert_eq!(doc.theme_mode(), "Dark");
        doc.set_gpu_acceleration_enabled(false);
        let serialized = doc.to_json_string();
        assert!(serialized.contains("FutureExperimentalKey"));
        assert!(serialized.contains("99"));
        assert!(!doc.gpu_acceleration_enabled());
    }

    #[test]
    fn first_launch_backs_up_existing_settings_once() {
        let tmp = std::env::temp_dir().join(format!("mt-svc-settings-{}", uuid::Uuid::new_v4()));
        let platform = PlatformBundle::fake(tmp.clone());
        let sp = &platform.paths.settings_file;
        std::fs::create_dir_all(sp.parent().expect("parent")).expect("mkdir");
        std::fs::write(sp, r#"{"Version":1,"ThemeMode":"Dark","CustomTag":"kept"}"#)
            .expect("write");

        let fake_backend = Arc::new(FakeBackend::new());
        let path_clone = sp.clone();
        fake_backend.on("settings.store.read", move |_| {
            let text = std::fs::read_to_string(&path_clone).unwrap_or_default();
            Ok(json!({ "exists": true, "json": text }))
        });
        fake_backend.on("settings.normalize", |p| {
            Ok(json!({ "json": p["json"].as_str().unwrap_or("{}") }))
        });

        let svc = SettingsService::new(fake_backend, platform);
        let loaded = svc.load_on_startup();
        assert_eq!(loaded.theme_mode(), "Dark");
        assert_eq!(loaded.raw()["CustomTag"], "kept");
        let backup = svc
            .first_launch_backup_path()
            .expect("first launch backup created");
        assert_eq!(
            std::fs::read(&backup).expect("备份"),
            std::fs::read(&svc.platform.paths.settings_file).expect("原文件")
        );
        svc.load_on_startup();
        assert_eq!(svc.first_launch_backup_path().as_ref(), Some(&backup));

        // 在隔离目录模拟备份路径被普通文件占用，原设置仍可读但禁止覆盖。
        let backups = svc.platform.paths.backups_dir();
        std::fs::rename(&backups, tmp.join("saved-backups")).expect("移走测试备份目录");
        std::fs::write(&backups, b"occupied").expect("占用备份目录");
        let readonly = svc.load_on_startup();
        assert_eq!(readonly.theme_mode(), "Dark");
        assert!(
            svc.commit(readonly)
                .expect_err("不允许覆盖")
                .contains("备份失败")
        );
        let _ = std::fs::remove_dir_all(&tmp);
    }
}
