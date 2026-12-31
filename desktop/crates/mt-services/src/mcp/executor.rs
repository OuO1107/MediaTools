//! 9 个 MCP 工具执行器：复用 mt-services 既有服务与共享配置家。

use super::automation;
use super::catalog;
use crate::format_convert::{FormatConvertService, QueueRunEvent, QueueRunItemInput};
use crate::ingest_service::IngestService;
use crate::lut_service::LutSplitService;
use crate::parser_service::AssetParserService;
use crate::photo_layout::{ExportOutcome, PhotoLayoutService, split_by_orientation};
use crate::settings_service::SettingsDocument;
use crate::settings_service::SettingsService;
use crate::sorter_service::{
    CategorySlot, SorterGroupMode, SorterMode, SorterScanConfig, SorterService,
};
use crate::timeline_service::TimelineService;
use crate::tools_service::ToolsService;
use crate::watermark_service::WatermarkService;
use mt_backend::{Backend, CancelToken};
use mt_contract::batch::ItemOutcome;
use mt_contract::format::{FormatMediaCategory, FormatTargetSpec};
use mt_contract::ops::names;
use mt_contract::photo_layout::{LayoutExportSettings, LayoutModeState, PhotoWatermarkState};
use mt_contract::watermark::{WatermarkPresetState, WatermarkQueueItemState};
use mt_platform::PlatformBundle;
use serde_json::{Value, json};
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::Arc;

#[derive(Debug, Clone)]
pub struct ToolCallResult {
    pub ok: bool,
    pub payload: Value,
}

pub struct McpExecutor {
    config_dir: PathBuf,
    app_version: String,
    backend: Arc<dyn Backend>,
    platform: PlatformBundle,
    pub(super) settings: SettingsService,
}

impl McpExecutor {
    pub fn new(
        config_dir: PathBuf,
        backend: Arc<dyn Backend>,
        platform: PlatformBundle,
        app_version: String,
    ) -> Self {
        Self {
            settings: SettingsService::new(backend.clone(), platform.clone()),
            config_dir,
            app_version,
            backend,
            platform,
        }
    }

    pub fn execute(
        &self,
        tool_name: &str,
        args: &Value,
        settings: &SettingsDocument,
    ) -> Result<ToolCallResult, String> {
        let result = match tool_name {
            catalog::TOOL_GET_INGEST_STATUS => self.exec_ingest(args, settings),
            catalog::TOOL_CONVERT_FORMAT => self.exec_convert(args, settings),
            catalog::TOOL_SORT_MEDIA => self.exec_sort(args, settings),
            catalog::TOOL_UNDO_SORT => self.exec_undo(args, settings),
            catalog::TOOL_PARSE_MEDIA => self.exec_parse(args, settings),
            catalog::TOOL_APPLY_WATERMARK => self.exec_watermark(args, settings),
            catalog::TOOL_CREATE_PHOTO_LAYOUT => self.exec_layout(args, &self.config_dir),
            catalog::TOOL_SPLIT_LUT => self.exec_lut(args, &self.config_dir),
            catalog::TOOL_CONVERT_TIMELINE => self.exec_timeline(args, settings),
            other => {
                let response = automation::invoke(
                    self.backend.as_ref(),
                    names::AUTOMATION_EXECUTOR_UNKNOWN,
                    json!({"toolName": other, "errorCodes": catalog::error_codes()}),
                )?;
                return Ok(ToolCallResult {
                    ok: false,
                    payload: response.get("payload").cloned().unwrap_or(json!({})),
                });
            }
        };
        match result {
            Ok(r) => Ok(r),
            Err(err) => {
                let response = automation::invoke(
                    self.backend.as_ref(),
                    names::AUTOMATION_EXECUTOR_CAUGHT,
                    json!({
                        "toolName": tool_name,
                        "kind": "exception",
                        "message": err,
                        "errorCodes": catalog::error_codes()
                    }),
                )?;
                Ok(ToolCallResult {
                    ok: false,
                    payload: response.get("payload").cloned().unwrap_or(json!({})),
                })
            }
        }
    }

    fn tools_service(&self) -> ToolsService {
        ToolsService::new(self.backend.clone(), self.platform.clone())
    }

    fn resolve_tool_path(&self, settings: &SettingsDocument, id: &str) -> Option<String> {
        let configured = settings.tool_path(id);
        if !configured.trim().is_empty() && Path::new(&configured).is_file() {
            return Some(configured);
        }
        let status = self.tools_service().probe_one(id, &configured);
        if status.ready {
            return status.path;
        }
        if id == "orientation-model" {
            let bundled = self
                .platform
                .paths
                .base_directory
                .join("Assets/Models/orientation.onnx");
            if bundled.is_file() {
                return Some(bundled.to_string_lossy().into_owned());
            }
        }
        None
    }

    fn serialize_missing(
        &self,
        settings: &SettingsDocument,
        id: &str,
        display_name: Option<&str>,
    ) -> Value {
        let short = match id.to_ascii_lowercase().as_str() {
            "ffmpeg" => "ffmpeg".to_string(),
            "ffprobe" => "ffprobe".to_string(),
            "orientation-model" => "方向识别模型".to_string(),
            "mpv" => "MPV".to_string(),
            "onnx-runtime" => "ONNX 推理库".to_string(),
            "parse-video" => "parse-video".to_string(),
            other => display_name.unwrap_or(other).to_string(),
        };
        let impact = match id.to_ascii_lowercase().as_str() {
            "ffmpeg" => {
                "无法使用：格式转换的音视频与图片转码、准确模式方向识别抽帧、LUT 视频帧提取、FFmpeg 视频回退预览与音频预览。"
            }
            "ffprobe" => {
                "无法使用：素材整理的视频元数据与旋转角度探测、剪映转达芬奇的时间码与帧率读取、格式转换的视频流复制预判。"
            }
            "orientation-model" => "无法使用：图片与视频的自动横竖方向智能识别。",
            "mpv" => "无法使用：LUT 拆分页面的 MPV 实时视频预览（仅可查看静帧）。",
            "onnx-runtime" => "无法使用：方向识别模型的 ONNX / DirectML 推理加速。",
            "parse-video" => {
                "无法使用：媒体解析页的 parse-video 本地解析源（仍可手动切换 flyparse）。"
            }
            _ => "无法使用依赖此工具的相关功能。",
        };
        let recorded = settings.tool_path(id);
        json!({
            "id": id,
            "shortName": short,
            "displayName": display_name.map(ToOwned::to_owned).unwrap_or_else(|| short.clone()),
            "impact": impact,
            "recordedPath": if recorded.trim().is_empty() { Value::Null } else { Value::String(recorded) }
        })
    }

    fn missing_tools(&self, settings: &SettingsDocument) -> Vec<Value> {
        let tools = self.tools_service();
        let mut out = Vec::new();
        for def in tools.definitions() {
            if self.resolve_tool_path(settings, &def.id).is_none() {
                out.push(self.serialize_missing(settings, &def.id, Some(&def.display_name)));
            }
        }
        out
    }

    fn missing_tool(&self, settings: &SettingsDocument, id: &str) -> Value {
        let tools = self.tools_service();
        let display = tools
            .definitions()
            .iter()
            .find(|d| d.id == id)
            .map(|d| d.display_name.clone());
        self.serialize_missing(settings, id, display.as_deref())
    }

    // ── 1. get_ingest_status ──
    fn exec_ingest(
        &self,
        args: &Value,
        settings: &SettingsDocument,
    ) -> Result<ToolCallResult, String> {
        let default_root = self
            .platform
            .paths
            .ingest_default_destination_root()
            .to_string_lossy()
            .into_owned();
        let plan = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_GET_INGEST_STATUS_PLAN,
            json!({
                "args": args,
                "ingestDestinationRoot": settings.ingest_root(),
                "defaultDestinationRoot": default_root
            }),
        )?;
        let include_tools = plan
            .get("includeTools")
            .and_then(Value::as_bool)
            .unwrap_or(true);
        let dest_root = plan
            .get("destinationRoot")
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string();
        let ingest = IngestService::new(self.backend.clone(), self.platform.clone());
        let cards: Vec<Value> = ingest
            .list_drives()
            .into_iter()
            .map(|d| {
                let gib = 1024.0 * 1024.0 * 1024.0;
                json!({
                    "root": d.root,
                    "label": d.label,
                    "title": d.label,
                    "capacityBytes": d.total_bytes as i64,
                    "availableBytes": d.free_bytes as i64,
                    "spaceText": format!("{:.2} GiB 可用 / {:.2} GiB", d.free_bytes as f64 / gib, d.total_bytes as f64 / gib)
                })
            })
            .collect();
        let destination = build_destination_info(&dest_root, self.platform.drives.as_ref());
        let missing = if include_tools {
            Value::Array(self.missing_tools(settings))
        } else {
            json!([])
        };
        let raw = settings.raw();
        let payload = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_GET_INGEST_STATUS_FINISH,
            json!({
                "plan": plan,
                "settings": {
                    "ingestCopyXml": raw.get("IngestCopyXml").and_then(Value::as_bool).unwrap_or(false),
                    "ingestCopyAndSort": raw.get("IngestCopyAndSort").and_then(Value::as_bool).unwrap_or(true),
                    "ingestOpenOutputFolder": raw.get("IngestOpenOutputFolder").and_then(Value::as_bool).unwrap_or(true)
                },
                "cards": cards,
                "destination": destination,
                "appVersion": self.app_version,
                "configDirectory": self.config_dir.to_string_lossy(),
                "missingTools": missing
            }),
        )?;
        Ok(ToolCallResult { ok: true, payload })
    }

    // ── 2. convert_format ──
    fn exec_convert(
        &self,
        args: &Value,
        settings: &SettingsDocument,
    ) -> Result<ToolCallResult, String> {
        let fmt_raw = settings
            .raw()
            .get("FormatConvert")
            .cloned()
            .unwrap_or_else(|| json!({}));
        let prepared = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_CONVERT_FORMAT_PLAN_ARGS,
            json!({
                "args": args,
                "formatConvert": fmt_raw,
                "errorCodes": catalog::error_codes()
            }),
        )?;
        if prepared.get("blocked").and_then(Value::as_bool) == Some(true) {
            return Ok(blocked(prepared));
        }
        let plan = prepared.get("plan").cloned().unwrap_or_else(|| json!({}));
        let raw_inputs = string_list(plan.get("rawInputs"));
        let requested = plan
            .get("requestedTarget")
            .and_then(Value::as_str)
            .unwrap_or("")
            .trim()
            .to_string();
        let explicit_out = plan
            .get("explicitOutputDir")
            .and_then(Value::as_str)
            .unwrap_or("")
            .trim()
            .to_string();
        let settings_out = settings.format_output_dir();
        let effective_out = if !explicit_out.is_empty() {
            Some(absolute(&explicit_out))
        } else if !settings_out.trim().is_empty() {
            Some(settings_out)
        } else {
            None
        };

        let mut existing = Vec::new();
        let mut missing_inputs = Vec::new();
        for raw in &raw_inputs {
            let full = absolute(raw);
            if Path::new(&full).exists() {
                existing.push(full);
            } else {
                missing_inputs.push(raw.clone());
            }
        }
        let prefs = settings.format_preferences();
        let preferred_encrypted = settings.format_preferred_encrypted();
        let svc = FormatConvertService::new(self.backend.clone());
        let classified = svc
            .expand_and_classify(&existing, &prefs, &preferred_encrypted)
            .map_err(|err| err.to_string())?;
        let ffmpeg = self.resolve_tool_path(settings, "ffmpeg");
        let ffprobe = self.resolve_tool_path(settings, "ffprobe");
        let mut entries_json = Vec::new();
        struct Entry {
            source: String,
            category: FormatMediaCategory,
            badge: String,
            target: Option<FormatTargetSpec>,
            plan_error: Option<String>,
        }
        let mut entries: Vec<Entry> = Vec::new();
        for c in classified {
            let target = if requested.is_empty() {
                let id = c.default_target_id.clone();
                c.available_targets
                    .iter()
                    .find(|t| t.id == id)
                    .cloned()
                    .or_else(|| c.available_targets.first().cloned())
            } else {
                c.available_targets
                    .iter()
                    .find(|t| t.id == requested)
                    .cloned()
            };
            let (target, plan_error) = match target {
                Some(t) => (Some(t), None),
                None => {
                    let avail: Vec<String> =
                        c.available_targets.iter().map(|t| t.id.clone()).collect();
                    let err = format!(
                        "目标格式 '{}' 不适用于当前媒体类型（可用：{}）。",
                        requested,
                        avail.join("/")
                    );
                    (None, Some(err))
                }
            };
            let requires = requires_ffmpeg(c.category, target.as_ref());
            entries_json.push(if let Some(t) = &target {
                json!({
                    "path": c.source_path,
                    "category": category_name(c.category),
                    "sourceBadge": c.badge,
                    "targetId": t.id,
                    "targetLabel": t.display_label,
                    "isLossless": t.is_lossless,
                    "requiresFfmpeg": requires
                })
            } else {
                json!({
                    "path": c.source_path,
                    "category": category_name(c.category),
                    "sourceBadge": c.badge,
                    "planError": plan_error,
                    "requiresFfmpeg": false
                })
            });
            entries.push(Entry {
                source: c.source_path,
                category: c.category,
                badge: c.badge,
                target,
                plan_error,
            });
        }
        let missing_ffmpeg = if ffmpeg.is_none() {
            self.missing_tool(settings, "ffmpeg")
        } else {
            Value::Null
        };
        let plan_result = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_CONVERT_FORMAT_PLAN_RESULT,
            json!({
                "entries": entries_json,
                "missingInputs": missing_inputs,
                "ffmpegAvailable": ffmpeg.is_some(),
                "missingFfmpeg": missing_ffmpeg,
                "errorCodes": catalog::error_codes()
            }),
        )?;
        if plan_result.get("blocked").and_then(Value::as_bool) == Some(true) {
            return Ok(blocked(plan_result));
        }

        let mut items: Vec<QueueRunItemInput> = Vec::new();
        for (idx, e) in entries.iter().enumerate() {
            let source = &e.source;
            if let Some(t) = &e.target {
                let item_id = format!("mcp-{idx}");
                items.push(QueueRunItemInput {
                    item_id,
                    source_path: source.clone(),
                    file_name: Path::new(source)
                        .file_name()
                        .and_then(|s| s.to_str())
                        .unwrap_or(source)
                        .to_string(),
                    category: e.category,
                    source_badge: e.badge.clone(),
                    target: t.clone(),
                    stream_info: match e.category {
                        FormatMediaCategory::Audio | FormatMediaCategory::Video => svc
                            .probe_stream(
                                source,
                                ffprobe.as_deref().unwrap_or_default(),
                                CancelToken::new(),
                            ),
                        _ => None,
                    },
                    cancel: CancelToken::new(),
                });
            }
        }
        let events: std::sync::Mutex<Vec<QueueRunEvent>> = std::sync::Mutex::new(Vec::new());
        if !items.is_empty() {
            let ffs = ffmpeg.unwrap_or_default();
            let fsp = ffprobe.unwrap_or_default();
            let helper = self
                .platform
                .paths
                .base_directory
                .join("MediaTools.EncryptedMusicHelper.exe");
            let _ = svc.run_batch(
                items,
                effective_out.as_deref(),
                &ffs,
                &fsp,
                helper.is_file().then_some(helper.as_path()),
                CancelToken::new(),
                &|ev| {
                    if let Ok(mut g) = events.lock() {
                        g.push(ev);
                    }
                },
            );
        }
        let mut finished: HashMap<String, Either> = HashMap::new();
        if let Ok(g) = events.lock() {
            for ev in g.iter() {
                if let QueueRunEvent::ItemFinished {
                    item_id, outcome, ..
                } = ev
                {
                    let val = match outcome {
                        ItemOutcome::Done(r) => Either::Done(r.clone()),
                        ItemOutcome::Failed(msg) => Either::Failed(msg.clone()),
                        ItemOutcome::Cancelled => Either::Failed("已取消".to_string()),
                        ItemOutcome::TimedOut => Either::Failed("已超时".to_string()),
                    };
                    finished.insert(item_id.clone(), val);
                }
            }
        }
        let mut results = Vec::new();
        let mut output_dirs: Vec<String> = Vec::new();
        for (idx, e) in entries.iter().enumerate() {
            let source = &e.source;
            let item_id = format!("mcp-{idx}");
            if let Some(t) = &e.target {
                let mut ok = false;
                let mut out_path = String::new();
                let mut out_ext = String::new();
                let mut used_transcode = false;
                let mut summary = String::new();
                let error;
                match finished.get(&item_id) {
                    Some(Either::Done(r)) => {
                        ok = r.success;
                        out_path = r.output_path.clone();
                        out_ext = r.output_extension.clone();
                        used_transcode = r.used_transcode;
                        summary = r.summary_text.clone();
                        error = r.error_message.clone();
                    }
                    Some(Either::Failed(msg)) => error = msg.clone(),
                    None => error = "未返回转换结果".to_string(),
                }
                if ok && let Some(p) = Path::new(&out_path).parent() {
                    let d = p.to_string_lossy().into_owned();
                    if !d.is_empty() {
                        output_dirs.push(d);
                    }
                }
                results.push(json!({
                    "kind": "converted",
                    "sourcePath": source,
                    "category": category_name(e.category),
                    "sourceFormat": e.badge,
                    "targetId": t.id,
                    "targetLabel": t.display_label,
                    "ok": ok,
                    "outputPath": if out_path.is_empty() { Value::Null } else { Value::String(out_path) },
                    "outputExtension": out_ext,
                    "isLossless": t.is_lossless && !used_transcode,
                    "usedTranscode": used_transcode,
                    "summary": summary,
                    "error": error
                }));
            } else {
                results.push(json!({
                    "kind": "plan_error",
                    "sourcePath": source,
                    "category": category_name(e.category),
                    "sourceFormat": e.badge,
                    "error": e.plan_error.clone().unwrap_or_default()
                }));
            }
        }
        let payload = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_CONVERT_FORMAT_FINISH,
            json!({
                "results": results,
                "missingInputs": missing_inputs,
                "outputDirectories": output_dirs,
                "errorCodes": catalog::error_codes()
            }),
        )?;
        let ok = payload.get("ok").and_then(Value::as_bool).unwrap_or(false);
        Ok(ToolCallResult { ok, payload })
    }

    // ── 3. sort_media ──
    fn exec_sort(
        &self,
        args: &Value,
        settings: &SettingsDocument,
    ) -> Result<ToolCallResult, String> {
        let missing_all = Value::Array(self.missing_tools(settings));
        let resolved_ffmpeg = self.resolve_tool_path(settings, "ffmpeg");
        let resolved_ffprobe = self.resolve_tool_path(settings, "ffprobe");
        let resolved_model = self.resolve_tool_path(settings, "orientation-model");
        let raw = settings.raw();
        let sorter = raw.get("Sorter").cloned().unwrap_or_else(|| json!({}));
        let plan_response = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_SORT_MEDIA_PLAN,
            json!({
                "args": args,
                "sorter": {
                    "lastRoot": sorter.get("LastRoot").cloned().unwrap_or(json!("")),
                    "lastManifestPath": sorter.get("LastManifestPath").cloned().unwrap_or(json!("")),
                    "dryRun": sorter.get("DryRun").cloned().unwrap_or(json!(false)),
                    "sortByOrientation": sorter.get("SortByOrientation").cloned().unwrap_or(json!(false)),
                    "orientationMode": sorter.get("OrientationMode").cloned().unwrap_or(json!(0)),
                    "groupMode": sorter.get("GroupMode").cloned().unwrap_or(json!(0)),
                    "workers": sorter.get("Workers").cloned().unwrap_or(json!(32)),
                    "fixWrongRotation": sorter.get("FixWrongRotation").cloned().unwrap_or(json!(false)),
                    "ffmpegPath": sorter.get("FfmpegPath").cloned().unwrap_or(json!("")),
                    "ffprobePath": sorter.get("FfprobePath").cloned().unwrap_or(json!(""))
                },
                "onnxModelPath": settings.raw().get("OnnxModelPath").cloned().unwrap_or(json!("")),
                "gpuAccelerationEnabled": settings.gpu_acceleration_enabled(),
                "resolved": {
                    "ffmpeg": resolved_ffmpeg,
                    "ffprobe": resolved_ffprobe,
                    "orientationModel": resolved_model
                },
                "missingTools": missing_all,
                "errorCodes": catalog::error_codes()
            }),
        )?;
        if plan_response.get("blocked").and_then(Value::as_bool) == Some(true) {
            return Ok(blocked(plan_response));
        }
        let plan = plan_response
            .get("plan")
            .cloned()
            .unwrap_or_else(|| json!({}));
        let directory = plan
            .get("directory")
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string();
        let mode = plan
            .get("mode")
            .and_then(Value::as_str)
            .unwrap_or("extension")
            .to_string();
        let dry_run = plan.get("dryRun").and_then(Value::as_bool).unwrap_or(true);
        let opt = plan.get("options").cloned().unwrap_or_else(|| json!({}));
        let mode_enum = match mode.as_str() {
            "orientation_fast" => SorterMode::OrientationFast,
            "orientation_accurate" => SorterMode::OrientationAccurate,
            _ => SorterMode::Extension,
        };
        let group_mode = match opt.get("groupMode").and_then(Value::as_i64).unwrap_or(0) {
            1 => SorterGroupMode::SingleGroup,
            2 => SorterGroupMode::ByDate,
            _ => SorterGroupMode::AutoDate,
        };
        let cfg = SorterScanConfig {
            mode: mode_enum,
            group_mode,
            horizontal_folder: settings.horizontal_folder_name(),
            vertical_folder: settings.vertical_folder_name(),
            ffmpeg_path: opt
                .get("ffmpegPath")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_string(),
            ffprobe_path: opt
                .get("ffprobePath")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_string(),
            onnx_model_path: opt
                .get("onnxModelPath")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_string(),
            onnx_runtime_path: self
                .resolve_tool_path(settings, "onnx-runtime")
                .unwrap_or_default(),
            enable_direct_ml: opt
                .get("enableDirectMl")
                .and_then(Value::as_bool)
                .unwrap_or(false),
            delete_originals_after_verify: false,
        };
        let sorter_svc = SorterService::new(self.backend.clone(), self.platform.clone());
        let scan = sorter_svc.scan(&directory, None, &cfg, CancelToken::new())?;
        let mut items = scan.items;
        let counts = scan.counts;
        let run = if dry_run {
            None
        } else {
            Some(sorter_svc.execute_sort(&directory, &mut items, &cfg, CancelToken::new())?)
        };
        let manifest_path = run
            .as_ref()
            .and_then(|r| r.manifest_path.as_deref())
            .unwrap_or_default();
        let run_files: Vec<Value> = items
            .iter()
            .map(|i| {
                json!({
                    "path": i.source_path, "targetPath": i.target_path, "isVideo": i.is_video,
                    "category": format!("{:?}", i.slot), "group": i.group_name,
                    "review": i.slot == CategorySlot::Review, "error": i.reason
                })
            })
            .collect();
        // dryRun 不产生新批次，manifestPath/undoRecordPath 必须为空，绝不能回退成
        // 设置中记录的旧批次路径（点验观察项：sort_media dryRun 疑似回退旧批次）。
        let undo_record_path = if manifest_path.trim().is_empty() {
            String::new()
        } else {
            let record = automation::invoke(
                self.backend.as_ref(),
                names::AUTOMATION_SORT_MEDIA_RECORD,
                json!({
                    "resultManifestPath": manifest_path,
                    "lastManifestPath": sorter.get("LastManifestPath").and_then(Value::as_str).unwrap_or(""),
                    "lastUndoRecordPath": manifest_path
                }),
            )?;
            record
                .get("undoRecordPath")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_string()
        };
        let mut record_index_error: Option<String> = None;
        if !manifest_path.is_empty() {
            let mut updated = settings.clone();
            if let Some(obj) = updated.raw_mut().as_object_mut() {
                let s = obj.entry("Sorter").or_insert_with(|| json!({}));
                if let Some(so) = s.as_object_mut() {
                    so.insert("LastRoot".into(), json!(directory));
                    so.insert("LastManifestPath".into(), json!(undo_record_path));
                }
            }
            if let Err(err) = self.settings.commit(updated) {
                record_index_error = Some(err);
            }
        }
        let result_json = json!({
            "success": run.as_ref().is_none_or(|r| r.review_count == 0),
            "cancelled": run.as_ref().is_some_and(|r| r.cancelled),
            "message": run.as_ref().map_or(&scan.message, |r| &r.message),
            "files": run_files,
            "copied": run.as_ref().map_or(0, |r| r.organized_count),
            "skipped": run.as_ref().map_or(0, |r| r.skipped_count),
            "review": run.as_ref().map_or(counts.review, |r| r.review_count),
            "rotationFixedCount": items.iter().filter(|i| i.organized && i.probe_source == "onnx_corrects_metadata_v1").count(),
            "horizontalCount": counts.horizontal,
            "verticalCount": counts.vertical,
            "squareCount": counts.square,
            "imageRawCount": counts.image,
            "reviewCount": counts.review,
            "reportPath": Value::Null,
            "markdownReportPath": Value::Null
        });
        let mut req = json!({
            "plan": plan,
            "result": result_json,
            "undoRecordPath": undo_record_path,
            "errorCodes": catalog::error_codes()
        });
        if let Some(err) = record_index_error {
            req["recordIndexError"] = json!(err);
        }
        let payload = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_SORT_MEDIA_FINISH,
            req,
        )?;
        let ok = payload.get("ok").and_then(Value::as_bool).unwrap_or(false);
        Ok(ToolCallResult { ok, payload })
    }

    // ── 4. undo_sort ──
    fn exec_undo(
        &self,
        args: &Value,
        settings: &SettingsDocument,
    ) -> Result<ToolCallResult, String> {
        let last_manifest = raw_str(settings, &["Sorter", "LastManifestPath"]);
        let plan_response = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_UNDO_SORT_PLAN,
            json!({
                "args": args,
                "settingsLastManifestPath": last_manifest,
                "errorCodes": catalog::error_codes()
            }),
        )?;
        if plan_response.get("blocked").and_then(Value::as_bool) == Some(true) {
            return Ok(blocked(plan_response));
        }
        let plan = plan_response
            .get("plan")
            .cloned()
            .unwrap_or_else(|| json!({}));
        let manifest_path = plan
            .get("manifestPath")
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string();
        let svc = SorterService::new(self.backend.clone(), self.platform.clone());
        let (can, reason) = svc.can_undo(&manifest_path);
        if !can {
            let unavailable = automation::invoke(
                self.backend.as_ref(),
                names::AUTOMATION_UNDO_SORT_UNAVAILABLE,
                json!({
                    "manifestPath": manifest_path,
                    "reason": reason,
                    "errorCodes": catalog::error_codes()
                }),
            )?;
            return Ok(blocked(unavailable));
        }
        let result = svc.undo(&manifest_path)?;
        let result_json = json!({
            "success": result.success,
            "manifestPath": result.manifest_path,
            "restoredCount": result.restored_count,
            "skippedCount": result.skipped_count,
            "rotationRestoredCount": result.rotation_restored_count,
            "skippedItems": result.skipped_items,
            "message": result.message
        });
        let result_plan = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_UNDO_SORT_RESULT_PLAN,
            json!({
                "plan": plan,
                "result": result_json,
                "settingsLastManifestPath": last_manifest,
                "errorCodes": catalog::error_codes()
            }),
        )?;
        let complete = result_plan
            .get("complete")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let clear_index = result_plan
            .get("clearIndex")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let mut save_error: Option<String> = None;
        if clear_index {
            let mut updated = settings.clone();
            if let Some(obj) = updated.raw_mut().as_object_mut() {
                let s = obj.entry("Sorter").or_insert_with(|| json!({}));
                if let Some(so) = s.as_object_mut() {
                    so.insert("LastManifestPath".into(), json!(""));
                }
            }
            if let Err(err) = self.settings.commit(updated) {
                save_error = Some(err);
            }
        }
        let can_undo_again = !complete && svc.can_undo(&manifest_path).0;
        let mut req = json!({
            "plan": plan,
            "result": result_json,
            "settingsLastManifestPath": last_manifest,
            "canUndoAgain": can_undo_again,
            "errorCodes": catalog::error_codes()
        });
        if let Some(err) = save_error {
            req["saveError"] = json!(err);
        }
        let payload = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_UNDO_SORT_FINISH,
            req,
        )?;
        let ok = payload.get("ok").and_then(Value::as_bool).unwrap_or(false);
        Ok(ToolCallResult { ok, payload })
    }

    // ── 5. parse_media ──
    fn exec_parse(
        &self,
        args: &Value,
        settings: &SettingsDocument,
    ) -> Result<ToolCallResult, String> {
        let plan_response = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_PARSE_MEDIA_PLAN,
            json!({
                "args": args,
                "configDirectory": self.config_dir.to_string_lossy(),
                "errorCodes": catalog::error_codes()
            }),
        )?;
        if plan_response.get("blocked").and_then(Value::as_bool) == Some(true) {
            return Ok(blocked(plan_response));
        }
        let mut plan = plan_response
            .get("plan")
            .cloned()
            .unwrap_or_else(|| json!({}));
        let raw_input = plan
            .get("rawInput")
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string();
        let parser = AssetParserService::new(self.backend.clone(), self.platform.clone());
        let links = parser.extract_links(&raw_input);
        let link = links
            .first()
            .cloned()
            .unwrap_or_else(|| raw_input.trim().to_string());
        let link_valid = link.starts_with("http://") || link.starts_with("https://");
        let validated = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_PARSE_MEDIA_VALIDATE_URL,
            json!({
                "plan": plan,
                "link": link,
                "linkValid": link_valid,
                "errorCodes": catalog::error_codes()
            }),
        )?;
        if validated.get("blocked").and_then(Value::as_bool) == Some(true) {
            return Ok(blocked(validated));
        }
        plan = validated.get("plan").cloned().unwrap_or_else(|| json!({}));
        let explicit_source = plan
            .get("explicitSource")
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string();
        let selected_source = if !explicit_source.trim().is_empty() {
            parser.normalize_source(&explicit_source)
        } else {
            let store = parser.load_local_store();
            let s = store.options.parse_source;
            let n = parser.normalize_source(&s);
            if n.is_empty() {
                "parse-video".to_string()
            } else {
                n
            }
        };
        plan["selectedSource"] = json!(selected_source);
        let parse_video_exe = self
            .resolve_tool_path(settings, "parse-video")
            .unwrap_or_default();
        let parsed = match parser.parse_link(&link, &selected_source, &parse_video_exe) {
            Ok(p) => p,
            Err(message) => {
                let lower = message.to_lowercase();
                let (kind, missing) = if lower.contains("parse-video")
                    && (message.contains("未找到") || lower.contains("not found"))
                {
                    (
                        "tool_missing",
                        Some(self.missing_tool(settings, "parse-video")),
                    )
                } else if message.contains("登录")
                    || message.contains("账号")
                    || message.contains("会话")
                {
                    ("auth", None)
                } else {
                    ("api", None)
                };
                let mut req =
                    json!({"kind": kind, "message": message, "errorCodes": catalog::error_codes()});
                if let Some(m) = missing {
                    req["missingTool"] = m;
                }
                let response = automation::invoke(
                    self.backend.as_ref(),
                    names::AUTOMATION_PARSE_MEDIA_EXCEPTION,
                    req,
                )?;
                return Ok(ToolCallResult {
                    ok: false,
                    payload: response.get("payload").cloned().unwrap_or(json!({})),
                });
            }
        };
        let media_items: Vec<Value> = parsed
            .media_items
            .iter()
            .map(|it| {
                json!({
                    "id": it.id,
                    "name": it.name,
                    "type": it.media_type,
                    "quality": it.quality,
                    "bitrate": it.bitrate,
                    "format": it.format,
                    "size": it.size,
                    "url": it.url,
                    "thumbnailUrl": it.thumbnail_url
                })
            })
            .collect();
        let parsed_json = json!({
            "isEmpty": parsed.title.trim().is_empty() && parsed.text.trim().is_empty() && parsed.media_items.is_empty(),
            "title": parsed.title,
            "text": parsed.text,
            "summary": parsed.summary,
            "usedImageFallback": parsed.used_image_fallback,
            "fallbackReason": parsed.fallback_reason,
            "mediaItems": media_items
        });
        let after = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_PARSE_MEDIA_AFTER_PARSE,
            json!({
                "plan": plan,
                "parsed": parsed_json,
                "errorCodes": catalog::error_codes()
            }),
        )?;
        let action = after
            .get("action")
            .and_then(Value::as_str)
            .unwrap_or("finish");
        if action == "error" {
            return Ok(ToolCallResult {
                ok: false,
                payload: after.get("payload").cloned().unwrap_or(json!({})),
            });
        }
        let mut finish_req = json!({
            "plan": plan,
            "parsed": parsed_json,
            "errorCodes": catalog::error_codes()
        });
        if action == "download" {
            let entry = after["selectedIndex"]
                .as_u64()
                .and_then(|index| parsed.media_items.get(index as usize))
                .ok_or("解析结果中缺少指定的清晰度条目")?;
            let explicit_dir = plan
                .get("explicitDownloadDir")
                .and_then(Value::as_str)
                .unwrap_or("")
                .trim()
                .to_string();
            let download_dir = if !explicit_dir.is_empty() {
                PathBuf::from(absolute(&explicit_dir))
            } else {
                let store = parser.load_local_store();
                let saved = store.options.download_directory;
                if !saved.trim().is_empty() {
                    PathBuf::from(absolute(&saved))
                } else {
                    self.platform.paths.downloads_dir().join("MediaTools")
                }
            };
            std::fs::create_dir_all(&download_dir).map_err(|err| err.to_string())?;
            let dl_res = parser.download_media_item(
                &parsed.title,
                &link,
                &selected_source,
                entry,
                &download_dir,
                CancelToken::new(),
                &|_, _| {},
            );
            finish_req["download"] = match dl_res {
                Ok(path) => json!({
                    "completed": true,
                    "status": "Completed",
                    "path": path,
                    "error": ""
                }),
                Err(err) => {
                    let status = if err.contains("取消") {
                        "Cancelled"
                    } else {
                        "Failed"
                    };
                    json!({
                        "completed": false,
                        "status": status,
                        "path": "",
                        "error": err
                    })
                }
            };
        }
        let payload = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_PARSE_MEDIA_FINISH,
            finish_req,
        )?;
        let ok = payload.get("ok").and_then(Value::as_bool).unwrap_or(false);
        Ok(ToolCallResult { ok, payload })
    }

    // ── 6. apply_watermark ──
    fn exec_watermark(
        &self,
        args: &Value,
        settings: &SettingsDocument,
    ) -> Result<ToolCallResult, String> {
        let service = WatermarkService::new(self.backend.clone(), self.platform.clone());
        let mut options = service.load_options(settings);
        let active = options
            .presets
            .iter()
            .find(|p| p.id.eq_ignore_ascii_case(&options.active_preset_id))
            .cloned();
        let presets_json: Vec<Value> = options
            .presets
            .iter()
            .map(|p| json!({"id": p.id, "name": p.name, "opacity": p.opacity}))
            .collect();
        let active_json = active
            .as_ref()
            .map(|p| json!({"id": p.id, "name": p.name, "opacity": p.opacity}))
            .unwrap_or(Value::Null);
        let plan_response = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_APPLY_WATERMARK_PLAN,
            json!({
                "args": args,
                "watermark": {"activePreset": active_json, "presets": presets_json},
                "errorCodes": catalog::error_codes()
            }),
        )?;
        if plan_response.get("blocked").and_then(Value::as_bool) == Some(true) {
            return Ok(blocked(plan_response));
        }
        if let Some(msg) = plan_response.get("throw").and_then(Value::as_str) {
            return Err(msg.to_string());
        }
        let plan = plan_response
            .get("plan")
            .cloned()
            .unwrap_or_else(|| json!({}));
        let preset_id = plan
            .get("presetId")
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string();
        let Some(preset_index) = options
            .presets
            .iter()
            .position(|p| p.id.eq_ignore_ascii_case(&preset_id))
        else {
            return Err(format!("原生返回的水印预设不存在：{preset_id}"));
        };
        if let Some(op) = plan.get("opacity").and_then(Value::as_f64) {
            options.presets[preset_index].opacity = op;
        }
        let preset: WatermarkPresetState = options.presets[preset_index].clone();
        options.active_preset_id = preset.id.clone();
        let explicit_out = plan
            .get("explicitOutputDir")
            .and_then(Value::as_str)
            .unwrap_or("")
            .trim()
            .to_string();
        if !explicit_out.is_empty() {
            options.use_custom_output_directory = true;
            options.custom_output_directory = absolute(&explicit_out);
        }
        if let Some(fmt) = plan.get("outputFormat").and_then(Value::as_str) {
            options.output_format = match fmt.to_ascii_lowercase().as_str() {
                "jpeg" | "jpg" => 1,
                "png" => 2,
                "auto" | "original" | "" => 0,
                other => return Err(format!("无效的 outputFormat：{other}")),
            };
        }
        let raw_inputs = string_list(plan.get("rawInputs"));
        let probed = service.expand_and_probe_images(&raw_inputs)?;
        let mut probed_json = Vec::new();
        let mut queue_items: Vec<WatermarkQueueItemState> = Vec::new();
        for item in &probed {
            let portrait = item.height > item.width;
            let ready = service.is_slot_ready(&preset, portrait);
            probed_json.push(json!({
                "ok": true,
                "sourcePath": item.source_path,
                "portrait": portrait,
                "ready": ready
            }));
            queue_items.push(WatermarkQueueItemState {
                source_path: item.source_path.clone(),
                source_root: item.source_root.clone(),
                display_width: item.width,
                display_height: item.height,
                override_mode: 0,
                status: String::new(),
            });
        }
        let prepared = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_APPLY_WATERMARK_PREPARE_EXPORT,
            json!({
                "plan": plan,
                "expandedCount": probed.len(),
                "probed": probed_json,
                "errorCodes": catalog::error_codes()
            }),
        )?;
        if prepared.get("blocked").and_then(Value::as_bool) == Some(true) {
            return Ok(blocked(prepared));
        }
        let export_plan = prepared.get("plan").cloned().unwrap_or_else(|| json!({}));
        let ready_indices: Vec<usize> = export_plan
            .get("readyIndices")
            .and_then(Value::as_array)
            .map(|arr| {
                arr.iter()
                    .filter_map(|v| v.as_u64().map(|n| n as usize))
                    .collect()
            })
            .unwrap_or_default();
        let ready_queue: Vec<WatermarkQueueItemState> = ready_indices
            .iter()
            .filter_map(|i| queue_items.get(*i).cloned())
            .collect();
        let summary = service.run_export_batch(&ready_queue, &options, CancelToken::new())?;
        let mut outputs_map: HashMap<String, String> = HashMap::new();
        for (src, dst) in &summary.outputs {
            outputs_map.insert(src.clone(), dst.clone());
        }
        let mut failures_map: HashMap<String, String> = HashMap::new();
        for (src, err) in &summary.failures {
            failures_map.insert(src.clone(), err.clone());
        }
        let ready_results: Vec<Value> = ready_queue
            .iter()
            .map(|item| {
                if let Some(out) = outputs_map.get(&item.source_path) {
                    json!({"found": true, "sourcePath": item.source_path, "outputPath": out})
                } else {
                    json!({
                        "found": false,
                        "sourcePath": item.source_path,
                        "error": failures_map.get(&item.source_path).cloned().unwrap_or_default()
                    })
                }
            })
            .collect();
        let payload = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_APPLY_WATERMARK_FINISH,
            json!({
                "plan": export_plan,
                "readyResults": ready_results,
                "errorCodes": catalog::error_codes()
            }),
        )?;
        let ok = payload.get("ok").and_then(Value::as_bool).unwrap_or(false);
        Ok(ToolCallResult { ok, payload })
    }

    // ── 7. create_photo_layout ──
    fn exec_layout(&self, args: &Value, config_dir: &Path) -> Result<ToolCallResult, String> {
        let plan_response = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_CREATE_PHOTO_LAYOUT_PLAN,
            json!({"args": args, "errorCodes": catalog::error_codes()}),
        )?;
        if plan_response.get("blocked").and_then(Value::as_bool) == Some(true) {
            return Ok(blocked(plan_response));
        }
        let plan = plan_response
            .get("plan")
            .cloned()
            .unwrap_or_else(|| json!({}));
        let raw_inputs = string_list(plan.get("rawInputs"));
        let service = PhotoLayoutService::new(self.backend.clone());
        let snapshot = service.load_state(config_dir);
        let mut layout: LayoutModeState = snapshot.layout.clone();
        let mode_arg = plan.get("mode").and_then(Value::as_str).unwrap_or("");
        if !mode_arg.is_empty() {
            layout.mode = match mode_arg {
                "horizontal" => 0,
                "vertical" => 1,
                "grid" => 2,
                "justified" => 3,
                other => return Err(format!("原生返回了未知拼版模式：{other}")),
            };
        }
        if let Some(v) = plan.get("gap").and_then(Value::as_i64) {
            layout.gap = v as i32;
        }
        if let Some(v) = plan.get("rows").and_then(Value::as_i64) {
            layout.rows = v as i32;
        }
        if let Some(v) = plan.get("columns").and_then(Value::as_i64) {
            layout.columns = v as i32;
        }

        let known_sources: Vec<String> = snapshot
            .landscape
            .iter()
            .chain(snapshot.portrait.iter())
            .map(|p| p.source_path.clone())
            .collect();
        let photos = match service.import_and_probe(&raw_inputs, &known_sources) {
            Ok(p) if !p.is_empty() => p,
            Ok(_) => {
                let response = automation::invoke(
                    self.backend.as_ref(),
                    names::AUTOMATION_CREATE_PHOTO_LAYOUT_IMPORT_FAILED,
                    json!({"errorCodes": catalog::error_codes()}),
                )?;
                return Ok(ToolCallResult {
                    ok: false,
                    payload: response.get("payload").cloned().unwrap_or(json!({})),
                });
            }
            Err(err) => {
                let response = automation::invoke(
                    self.backend.as_ref(),
                    names::AUTOMATION_CREATE_PHOTO_LAYOUT_IMPORT_FAILED,
                    json!({"warning": err, "errorCodes": catalog::error_codes()}),
                )?;
                return Ok(ToolCallResult {
                    ok: false,
                    payload: response.get("payload").cloned().unwrap_or(json!({})),
                });
            }
        };
        let photo_count = photos.len();
        let mut settings_layout: LayoutExportSettings = snapshot.export_settings.clone();
        let format_arg = plan.get("format").and_then(Value::as_str).unwrap_or("");
        if format_arg == "png" {
            settings_layout.format = 1;
        } else if format_arg == "jpg" {
            settings_layout.format = 0;
        }
        if let Some(v) = plan.get("outputWidth").and_then(Value::as_i64) {
            settings_layout.output_width = v as i32;
        }
        if let Some(v) = plan.get("maxSizeMb").and_then(Value::as_f64) {
            settings_layout.maximum_file_size_megabytes = v;
        }
        if let Some(v) = plan.get("transparentBackground").and_then(Value::as_bool) {
            settings_layout.transparent_background = v;
        }
        let use_saved_watermark = plan
            .get("useSavedWatermark")
            .and_then(Value::as_bool)
            .unwrap_or(true);
        let watermark = if use_saved_watermark {
            Some(snapshot.watermark.clone())
        } else {
            Some(PhotoWatermarkState::default())
        };
        let output_width = settings_layout.output_width;
        let (mut landscape, mut portrait) = split_by_orientation(photos);
        let _ = service.compute_layout(&mut landscape, &layout, output_width);
        let _ = service.compute_layout(&mut portrait, &layout, output_width);
        let sources: Vec<String> = landscape
            .iter()
            .chain(portrait.iter())
            .map(|p| p.source_path.clone())
            .collect();
        let workspace_output = service
            .resolve_output_directory(&snapshot.export_settings.output_directory, &sources)
            .unwrap_or_default();
        let output_resp = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_CREATE_PHOTO_LAYOUT_OUTPUT_DIR,
            json!({
                "plan": plan,
                "workspaceOutputDirectory": workspace_output,
                "errorCodes": catalog::error_codes()
            }),
        )?;
        if output_resp.get("blocked").and_then(Value::as_bool) == Some(true) {
            return Ok(blocked(output_resp));
        }
        let output_dir = output_resp
            .get("outputDir")
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string();
        settings_layout.output_directory = output_dir.clone();
        let outcome = service.export_all(
            &landscape,
            &portrait,
            &layout,
            &settings_layout,
            watermark.as_ref(),
            CancelToken::new(),
        );
        let (committed, mut last_feedback, png_limit_exceeded) = match outcome {
            ExportOutcome::Done { generated, .. } => (generated, String::new(), false),
            ExportOutcome::PngExceedsLimit { max_mb, actual_mb } => (
                Vec::new(),
                format!("PNG 成品超过体积上限（{actual_mb:.2} MB > {max_mb} MB），已取消导出。"),
                true,
            ),
            ExportOutcome::Cancelled => (Vec::new(), "照片拼版导出已取消。".to_string(), false),
            ExportOutcome::Failed(msg) => (Vec::new(), msg, false),
        };
        if last_feedback.is_empty() && !committed.is_empty() {
            last_feedback = format!("已导出 {} 张拼版成品。", committed.len());
        }
        let mode_string = match layout.mode {
            0 => "horizontal",
            1 => "vertical",
            2 => "grid",
            _ => "justified",
        };
        let finish = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_CREATE_PHOTO_LAYOUT_FINISH,
            json!({
                "plan": plan,
                "modeString": mode_string,
                "photoCount": photo_count,
                "outputDir": output_dir,
                "committed": committed,
                "lastFeedback": last_feedback,
                "pngLimitExceeded": png_limit_exceeded,
                "errorCodes": catalog::error_codes()
            }),
        )?;
        let payload = finish.get("payload").cloned().unwrap_or(finish);
        let ok = payload.get("ok").and_then(Value::as_bool).unwrap_or(false);
        Ok(ToolCallResult { ok, payload })
    }

    // ── 8. split_lut ──
    fn exec_lut(&self, args: &Value, config_dir: &Path) -> Result<ToolCallResult, String> {
        let plan_response = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_SPLIT_LUT_PLAN,
            json!({"args": args, "errorCodes": catalog::error_codes()}),
        )?;
        if plan_response.get("blocked").and_then(Value::as_bool) == Some(true) {
            return Ok(blocked(plan_response));
        }
        let plan = plan_response
            .get("plan")
            .cloned()
            .unwrap_or_else(|| json!({}));
        let raw_input = plan.get("rawInput").and_then(Value::as_str).unwrap_or("");
        let service = LutSplitService::new(self.backend.clone());
        let resolved_input = if raw_input.starts_with("builtin:") {
            let id = raw_input.trim_start_matches("builtin:");
            let cache_dir = config_dir.join("lut-builtin-cache");
            service
                .ensure_builtin_file(id, &cache_dir)
                .unwrap_or_else(|_| raw_input.to_string())
        } else {
            absolute(raw_input)
        };
        let resolved_response = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_SPLIT_LUT_RESOLVE,
            json!({
                "plan": plan,
                "resolvedInput": resolved_input,
                "configDirectory": self.config_dir.to_string_lossy(),
                "errorCodes": catalog::error_codes()
            }),
        )?;
        if resolved_response.get("blocked").and_then(Value::as_bool) == Some(true) {
            return Ok(blocked(resolved_response));
        }
        let resolved_plan = resolved_response
            .get("plan")
            .cloned()
            .unwrap_or_else(|| json!({}));
        let action = resolved_plan
            .get("action")
            .and_then(Value::as_str)
            .unwrap_or("export");
        let mode = resolved_plan
            .get("mode")
            .and_then(Value::as_str)
            .unwrap_or("all");
        let output_path = resolved_plan
            .get("outputPath")
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string();
        let source = service.load_cube(&resolved_input);
        let (success, cancelled, title, source_size, output_size, message, outputs, verifications) =
            match source {
                Err(err) => (
                    false,
                    false,
                    String::new(),
                    0i64,
                    0i64,
                    err,
                    Vec::<String>::new(),
                    Vec::<Value>::new(),
                ),
                Ok(src) => {
                    if action == "inspect" {
                        (
                            true,
                            false,
                            src.title.clone(),
                            src.size as i64,
                            src.size as i64,
                            format!(
                                "LUT 网格尺寸：{}³（{} 个采样点）。",
                                src.size,
                                src.size * src.size * src.size
                            ),
                            Vec::new(),
                            Vec::new(),
                        )
                    } else {
                        let color = resolved_plan
                            .get("colorStrength")
                            .and_then(Value::as_i64)
                            .unwrap_or(100) as i32;
                        let light = resolved_plan
                            .get("lightStrength")
                            .and_then(Value::as_i64)
                            .unwrap_or(100) as i32;
                        let protect = resolved_plan
                            .get("protect")
                            .and_then(Value::as_i64)
                            .unwrap_or(0) as i32;
                        let slog = resolved_plan
                            .get("slogConservative")
                            .and_then(Value::as_bool)
                            .unwrap_or(false);
                        let overwrite = resolved_plan
                            .get("overwrite")
                            .and_then(Value::as_bool)
                            .unwrap_or(false);
                        let target_size = resolved_plan.get("targetSize").and_then(Value::as_i64);
                        let precision = resolved_plan
                            .get("precision")
                            .and_then(Value::as_i64)
                            .unwrap_or(9);
                        let eo = resolved_response
                            .get("exportOptions")
                            .cloned()
                            .unwrap_or_else(|| json!({}));
                        let interp = i64::from(eo["interpolation"] == "Trilinear");
                        let modes: Vec<&str> = if mode == "all" {
                            vec!["color", "light", "original", "rebuild"]
                        } else {
                            vec![mode]
                        };
                        let mut outputs = Vec::new();
                        let mut errors = Vec::new();
                        let mut verifications = Vec::new();
                        for m in &modes {
                            let params = crate::lut_service::LutPreviewParams {
                                mode: m.to_string(),
                                color_strength: color,
                                light_strength: light,
                                protect,
                                slog_conservative: slog,
                                slog3_base: false,
                            };
                            let dest = if mode == "all" {
                                let name = service.suggested_filename(&src, &params, target_size);
                                Path::new(&output_path).join(name)
                            } else {
                                PathBuf::from(&output_path)
                            };
                            if !overwrite && dest.exists() {
                                errors.push(format!("输出文件已存在：{}", dest.to_string_lossy()));
                                continue;
                            }
                            match service.export_cube_verified(
                                &src,
                                &params,
                                target_size,
                                interp,
                                precision,
                                &dest,
                                CancelToken::new(),
                                overwrite,
                            ) {
                                Ok((path, check)) => {
                                    outputs.push(path);
                                    verifications.push(json!({
                                        "passed": check.grid_count_valid && check.all_finite && check.domain_preserved,
                                        "summary": format!("{}³ → {}³，38³ 采样校验通过", check.source_size, check.target_size),
                                        "maxChannelError": f64::from_bits(check.max_channel_bits as u64),
                                        "rmseChannel": f64::from_bits(check.rmse_channel_bits as u64)
                                    }));
                                }
                                Err(e) => errors.push(e),
                            }
                        }
                        let success = !outputs.is_empty() && errors.is_empty();
                        let message = if success {
                            format!("已导出 {} 个 LUT 文件。", outputs.len())
                        } else if !errors.is_empty() {
                            errors.join("；")
                        } else {
                            "未导出任何 LUT 文件。".to_string()
                        };
                        (
                            success,
                            false,
                            src.title.clone(),
                            src.size as i64,
                            target_size.unwrap_or(src.size as i64),
                            message,
                            outputs,
                            verifications,
                        )
                    }
                }
            };
        let result_json = json!({
            "success": success,
            "cancelled": cancelled,
            "title": title,
            "sourceSize": source_size,
            "size": output_size,
            "message": message,
            "outputs": outputs,
            "verifications": verifications
        });
        let payload = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_SPLIT_LUT_FINISH,
            json!({
                "plan": resolved_plan,
                "result": result_json,
                "errorCodes": catalog::error_codes()
            }),
        )?;
        let ok = payload.get("ok").and_then(Value::as_bool).unwrap_or(false);
        Ok(ToolCallResult { ok, payload })
    }

    // ── 9. convert_timeline ──
    fn exec_timeline(
        &self,
        args: &Value,
        settings: &SettingsDocument,
    ) -> Result<ToolCallResult, String> {
        let raw = settings.raw();
        let resolve_node = raw.get("Resolve").cloned().unwrap_or_else(|| json!({}));
        let default_draft = self
            .platform
            .paths
            .default_jianying_draft_root()
            .map(|p| p.to_string_lossy().into_owned())
            .unwrap_or_default();
        let plan_response = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_CONVERT_TIMELINE_PLAN,
            json!({
                "args": args,
                "workspaceDraftRoot": settings.draft_root(),
                "resolveDraftRoot": resolve_node.get("DraftRoot").cloned().unwrap_or(json!("")),
                "resolveOutputDirectory": resolve_node.get("OutputDirectory").cloned().unwrap_or(json!("")),
                "timecodeMode": resolve_node.get("TimecodeMode").cloned().unwrap_or(json!(0)),
                "defaultDraftRoot": default_draft,
                "errorCodes": catalog::error_codes()
            }),
        )?;
        if plan_response.get("blocked").and_then(Value::as_bool) == Some(true) {
            return Ok(blocked(plan_response));
        }
        let plan = plan_response
            .get("plan")
            .cloned()
            .unwrap_or_else(|| json!({}));
        let action = plan.get("action").and_then(Value::as_str).unwrap_or("");
        let timeline = TimelineService::new(self.backend.clone(), self.platform.clone());
        if action == "list_drafts" {
            let draft_root = plan
                .get("draftRoot")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_string();
            let projects = timeline.discover_projects(std::slice::from_ref(&draft_root), true);
            let projects_json: Vec<Value> = projects
                .iter()
                .map(|p| {
                    let drafts: Vec<Value> = p
                        .drafts
                        .iter()
                        .map(|d| {
                            json!({
                                "title": d.title,
                                "jsonPath": d.json_path,
                                "outputDirectory": d.output_directory,
                                "isSubTimeline": d.is_sub_timeline,
                                "modified": ticks_to_iso(d.modified_ticks)
                            })
                        })
                        .collect();
                    json!({
                        "name": p.name,
                        "path": p.path,
                        "draftCount": p.drafts.len(),
                        "modified": ticks_to_iso(p.modified_ticks),
                        "drafts": drafts
                    })
                })
                .collect();
            let payload = automation::invoke(
                self.backend.as_ref(),
                names::AUTOMATION_CONVERT_TIMELINE_FINISH_LIST,
                json!({
                    "plan": plan,
                    "projects": projects_json,
                    "errorCodes": catalog::error_codes()
                }),
            )?;
            return Ok(ToolCallResult { ok: true, payload });
        }
        let full_input = plan
            .get("inputPath")
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string();
        let output_dir = plan
            .get("outputDirectory")
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string();
        let output_types = plan
            .get("outputTypes")
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string();
        let ffprobe = self.resolve_tool_path(settings, "ffprobe");
        let mut missing = Vec::new();
        if ffprobe.is_none() {
            missing.push(self.missing_tool(settings, "ffprobe"));
        }
        let mut input_json = full_input.clone();
        if Path::new(&full_input).is_dir() {
            for name in ["draft_content.json", "draft_info.json"] {
                let candidate = Path::new(&full_input).join(name);
                if candidate.is_file() {
                    input_json = candidate.to_string_lossy().into_owned();
                    break;
                }
            }
        }
        let result_json = match timeline.run_conversion(
            &input_json,
            &output_dir,
            &output_types,
            ffprobe.as_deref().unwrap_or(""),
            None,
            CancelToken::new(),
            &|_, _| {},
        ) {
            Ok(resp) => json!({
                "success": true,
                "outputDirectory": resp.output_directory,
                "summaryPath": resp.summary_path,
                "finalXml": resp.summary.get("final_xml").cloned().unwrap_or(json!("")),
                "backupXml": resp.summary.get("backup_xml").cloned().unwrap_or(json!("")),
                "report": resp.summary.get("report").cloned().unwrap_or(json!("")),
                "message": resp.message
            }),
            Err(err) => json!({
                "success": false,
                "outputDirectory": output_dir,
                "summaryPath": "",
                "finalXml": "",
                "backupXml": "",
                "report": "",
                "message": err
            }),
        };
        let payload = automation::invoke(
            self.backend.as_ref(),
            names::AUTOMATION_CONVERT_TIMELINE_FINISH_CONVERT,
            json!({
                "plan": plan,
                "result": result_json,
                "missingTools": missing,
                "errorCodes": catalog::error_codes()
            }),
        )?;
        let ok = payload.get("ok").and_then(Value::as_bool).unwrap_or(false);
        Ok(ToolCallResult { ok, payload })
    }
}

enum Either {
    Done(mt_contract::format::FormatConvertResult),
    Failed(String),
}

fn blocked(response: Value) -> ToolCallResult {
    ToolCallResult {
        ok: false,
        payload: response
            .get("payload")
            .cloned()
            .unwrap_or_else(|| json!({})),
    }
}

fn absolute(raw: &str) -> String {
    let p = Path::new(raw);
    if p.is_absolute() {
        raw.to_string()
    } else {
        std::env::current_dir()
            .map(|cwd| cwd.join(p).to_string_lossy().into_owned())
            .unwrap_or_else(|_| raw.to_string())
    }
}

fn string_list(v: Option<&Value>) -> Vec<String> {
    match v {
        Some(Value::Array(arr)) => arr
            .iter()
            .filter_map(|x| x.as_str().map(ToOwned::to_owned))
            .collect(),
        Some(Value::String(s)) => vec![s.clone()],
        _ => Vec::new(),
    }
}

fn raw_str(settings: &SettingsDocument, path: &[&str]) -> String {
    let mut cur = settings.raw();
    for key in path {
        let Some(next) = cur.get(*key) else {
            return String::new();
        };
        cur = next;
    }
    cur.as_str().unwrap_or("").to_string()
}

fn category_name(c: FormatMediaCategory) -> &'static str {
    match c {
        FormatMediaCategory::Audio => "Audio",
        FormatMediaCategory::Video => "Video",
        FormatMediaCategory::Image => "Image",
        FormatMediaCategory::EncryptedMusic => "EncryptedMusic",
    }
}

fn requires_ffmpeg(cat: FormatMediaCategory, target: Option<&FormatTargetSpec>) -> bool {
    match cat {
        FormatMediaCategory::Audio
        | FormatMediaCategory::Video
        | FormatMediaCategory::EncryptedMusic => true,
        FormatMediaCategory::Image => target.map(|t| t.is_audio_extraction).unwrap_or(false),
    }
}

fn build_destination_info(dest_root: &str, drives: &dyn mt_platform::DriveProvider) -> Value {
    let path = PathBuf::from(absolute(dest_root));
    let mut info = json!({"path": dest_root, "exists": path.is_dir()});
    if let Some(root) = path.ancestors().last() {
        info["drive"] = json!(root);
        let space = drives.disk_space(root);
        info["driveReady"] = json!(space.is_some());
        if let Some((available, total)) = space {
            info["availableBytes"] = json!(available);
            info["totalBytes"] = json!(total);
            info["availableGiB"] = json!((available as f64 * 100.0 / 1073741824.0).round() / 100.0);
        }
    }
    info
}

fn ticks_to_iso(ticks: i64) -> String {
    if ticks <= 0 {
        return String::new();
    }
    // resolve.discovery 使用文件的 Windows FILETIME（1601-01-01 起的 100ns）。
    const UNIX_EPOCH_FILETIME: i64 = 116_444_736_000_000_000;
    let unix_secs = (ticks - UNIX_EPOCH_FILETIME).div_euclid(10_000_000);
    let days = unix_secs.div_euclid(86_400);
    let sod = unix_secs.rem_euclid(86_400);
    let (h, m, s) = (sod / 3600, (sod % 3600) / 60, sod % 60);
    let z = days + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let y = yoe + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let mo = if mp < 10 { mp + 3 } else { mp - 9 };
    let y = if mo <= 2 { y + 1 } else { y };
    format!("{y:04}-{mo:02}-{d:02}T{h:02}:{m:02}:{s:02}Z")
}
