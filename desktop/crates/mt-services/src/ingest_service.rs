use mt_backend::{Backend, BackendExt as _, CallControl, CancelToken};
use mt_contract::ingest::{
    IngestCopyFile, IngestCopyFileRequest, IngestCopyFileResponse, IngestCopyParallelism,
    IngestCopyParallelismRequest, IngestCopyPlan, IngestCopyPlanItem, IngestCopyPlanRequest,
    IngestExtractRootRequest, IngestManifestFile, IngestManifestLoad, IngestManifestLoadRequest,
    IngestManifestLoadResponse, IngestManifestWrite, IngestManifestWriteRequest, IngestScan,
    IngestScanEntry, IngestScanRequest, IngestScanResponse, IngestSuffixExtractRoot,
    IngestSuffixRequest, IngestSuffixResolve, IngestSuffixResolveRequest, IngestSuffixSanitize,
    IngestVerifyFile, IngestVerifyFileRequest, IngestVerifyFileResponse,
};
use mt_contract::settings::{IngestTemplateResolve, IngestTemplateResolveRequest};
use mt_platform::{PlatformBundle, RemovableDriveInfo};
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::{Instant, SystemTime, UNIX_EPOCH};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DiskSpaceLevel {
    Ok,
    Warning,
    Insufficient,
    Unknown,
}

#[derive(Debug, Clone)]
pub struct DiskSpaceStatus {
    pub level: DiskSpaceLevel,
    pub free_bytes: Option<u64>,
    pub message: String,
}

#[derive(Debug, Clone)]
pub struct IngestFileRow {
    pub relative_path: String,
    pub source: String,
    pub destination: String,
    pub source_size: u64,
    pub copied_bytes: u64,
    pub state: String, // "Pending" | "Copying" | "Copied" | "Verified" | "Failed" | "Conflict" | "Unsupported" | "Cancelled"
    pub error: String,
    pub source_sha256: String,
    pub destination_sha256: String,
}

#[derive(Debug, Clone)]
pub enum IngestEvent {
    Phase(String),
    Scanned {
        total_files: usize,
        total_bytes: u64,
        skipped_xml: i64,
        skipped_thumbnails: i64,
        skipped_system: i64,
    },
    FileStarted {
        index: usize,
        relative_path: String,
        size: u64,
    },
    FileProgress {
        index: usize,
        copied_bytes: u64,
        total_bytes: u64,
        speed_mb_s: f64,
    },
    FileDone {
        index: usize,
        state: String,
        error: String,
        copied_bytes: u64,
    },
    VerifyDone {
        index: usize,
        passed: bool,
        source_hash: String,
        dest_hash: String,
        error: String,
    },
}

#[derive(Debug, Clone)]
pub struct IngestSessionSummary {
    pub destination_dir: String,
    pub manifest_path: String,
    pub source_root: String,
    pub copied_count: usize,
    pub failed_count: usize,
    pub skipped_xml: i64,
    pub skipped_thumbnails: i64,
    pub skipped_system: i64,
    pub total_bytes: u64,
    pub elapsed_secs: f64,
    pub avg_mb_s: f64,
    pub peak_mb_s: f64,
    pub cancelled: bool,
    pub files: Vec<IngestFileRow>,
}

pub struct IngestService {
    backend: Arc<dyn Backend>,
    platform: PlatformBundle,
}

impl IngestService {
    pub fn new(backend: Arc<dyn Backend>, platform: PlatformBundle) -> Self {
        Self { backend, platform }
    }

    pub fn list_drives(&self) -> Vec<RemovableDriveInfo> {
        if self.platform.paths.is_isolated() {
            return self.platform.drives.list_removable_drives();
        }
        self.platform.drives.list_removable_drives()
    }

    pub fn disk_space_status(&self, dest: &Path, card_used_bytes: u64) -> DiskSpaceStatus {
        let Some(free) = self.platform.drives.available_free_bytes(dest) else {
            return DiskSpaceStatus {
                level: DiskSpaceLevel::Unknown,
                free_bytes: None,
                message: "暂无法读取目标磁盘可用空间".to_string(),
            };
        };
        let free_gib = free as f64 / (1024.0 * 1024.0 * 1024.0);
        if card_used_bytes > 0 && free < card_used_bytes {
            DiskSpaceStatus {
                level: DiskSpaceLevel::Insufficient,
                free_bytes: Some(free),
                message: format!("目标盘仅剩 {free_gib:.1} GiB，不足以容纳整卡数据"),
            }
        } else if card_used_bytes > 0 && (free as f64) < (card_used_bytes as f64) * 1.15 {
            DiskSpaceStatus {
                level: DiskSpaceLevel::Warning,
                free_bytes: Some(free),
                message: format!("目标盘余量偏紧（剩余 {free_gib:.1} GiB）"),
            }
        } else {
            DiskSpaceStatus {
                level: DiskSpaceLevel::Ok,
                free_bytes: Some(free),
                message: format!("目标盘可用 {free_gib:.1} GiB"),
            }
        }
    }

    pub fn sanitize_suffix(&self, suffix: &str) -> String {
        self.backend
            .call::<IngestSuffixSanitize>(
                &IngestSuffixRequest {
                    suffix: suffix.to_string(),
                },
                &CallControl::new(),
            )
            .map(|r| r.suffix)
            .unwrap_or_else(|_| suffix.trim().to_string())
    }

    pub fn extract_root(&self, picked: &str) -> (String, Option<String>) {
        self.backend
            .call::<IngestSuffixExtractRoot>(
                &IngestExtractRootRequest {
                    picked: picked.to_string(),
                },
                &CallControl::new(),
            )
            .map(|r| (r.root, r.one_off))
            .unwrap_or_else(|_| (picked.to_string(), None))
    }

    #[allow(clippy::too_many_arguments)]
    pub fn resolve_destination(
        &self,
        root: &str,
        template: &str,
        custom: Option<&str>,
        suffix: &str,
        year: i32,
        month: u32,
        day: u32,
    ) -> String {
        let auto = self
            .backend
            .call::<IngestTemplateResolve>(
                &IngestTemplateResolveRequest {
                    root: root.to_string(),
                    template: template.to_string(),
                    year,
                    month: month as i32,
                    day: day as i32,
                    project: String::new(),
                },
                &CallControl::new(),
            )
            .map(|r| r.path)
            .unwrap_or_else(|_| {
                let yy = year % 100;
                Path::new(root)
                    .join(format!("{yy:02}{month:02}"))
                    .join(format!("{yy:02}{month:02}{day:02}"))
                    .to_string_lossy()
                    .into_owned()
            });
        self.backend
            .call::<IngestSuffixResolve>(
                &IngestSuffixResolveRequest {
                    automatic: auto.clone(),
                    custom: custom.map(ToString::to_string),
                    suffix: (!suffix.trim().is_empty()).then(|| suffix.trim().to_string()),
                },
                &CallControl::new(),
            )
            .map(|r| r.final_path)
            .unwrap_or(auto)
    }

    pub fn scan_card(
        &self,
        root: &str,
        copy_xml: bool,
        cancel: CancelToken,
    ) -> Result<IngestScanResponse, String> {
        self.backend
            .call::<IngestScan>(
                &IngestScanRequest {
                    root: root.to_string(),
                    copy_xml,
                },
                &CallControl::with_cancel(cancel),
            )
            .map_err(|e| format!("扫描存储卡失败：{e}"))
    }

    pub fn run_copy_session(
        &self,
        source_root: &str,
        dest_dir: &str,
        copy_xml: bool,
        cancel: CancelToken,
        on_event: &(dyn Fn(IngestEvent) + Send + Sync),
    ) -> Result<IngestSessionSummary, String> {
        let started = Instant::now();
        on_event(IngestEvent::Phase("枚举中".to_string()));
        let scan = self.scan_card(source_root, copy_xml, cancel.clone())?;

        let mut rows: Vec<IngestFileRow> = scan
            .entries
            .iter()
            .filter(|e| !e.is_directory)
            .map(|e: &IngestScanEntry| {
                let dest = Path::new(dest_dir)
                    .join(&e.relative_path)
                    .to_string_lossy()
                    .into_owned();
                IngestFileRow {
                    relative_path: e.relative_path.clone(),
                    source: e.source.clone(),
                    destination: dest,
                    source_size: e.source_size.max(0) as u64,
                    copied_bytes: 0,
                    state: e.state.clone(),
                    error: e.error.clone(),
                    source_sha256: String::new(),
                    destination_sha256: String::new(),
                }
            })
            .collect();

        let total_bytes: u64 = rows.iter().map(|r| r.source_size).sum();
        on_event(IngestEvent::Scanned {
            total_files: rows.len(),
            total_bytes,
            skipped_xml: scan.skipped_xml,
            skipped_thumbnails: scan.skipped_thumbnails,
            skipped_system: scan.skipped_system,
        });

        std::fs::create_dir_all(dest_dir).map_err(|e| format!("创建目标目录失败：{e}"))?;
        let seek_penalty = self.platform.drives.disk_seek_penalty(Path::new(dest_dir));
        let _parallel = self
            .backend
            .call::<IngestCopyParallelism>(
                &IngestCopyParallelismRequest {
                    configured: 0,
                    incurs_seek_penalty: seek_penalty,
                },
                &CallControl::new(),
            )
            .map(|r| r.large)
            .unwrap_or(2);

        let plan_items: Vec<IngestCopyPlanItem> = rows
            .iter()
            .map(|r| IngestCopyPlanItem {
                destination: r.destination.clone(),
                source_size: r.source_size as i64,
                is_directory: false,
                state: r.state.clone(),
            })
            .collect();
        let _ = self.backend.call::<IngestCopyPlan>(
            &IngestCopyPlanRequest {
                items: plan_items,
                small_threshold: 2 * 1024 * 1024,
            },
            &CallControl::new(),
        );

        on_event(IngestEvent::Phase("拷贝中".to_string()));
        let mut copied_total_bytes = 0u64;
        let mut peak_mb_s = 0.0_f64;
        let mut cancelled = false;

        for (idx, row) in rows.iter_mut().enumerate() {
            if cancel.status() != 0 {
                row.state = "Cancelled".to_string();
                cancelled = true;
                continue;
            }
            if row.state != "Pending" {
                continue;
            }
            if let Some(parent) = Path::new(&row.destination).parent() {
                let _ = std::fs::create_dir_all(parent);
            }
            on_event(IngestEvent::FileStarted {
                index: idx,
                relative_path: row.relative_path.clone(),
                size: row.source_size,
            });
            let tmp_path = format!(
                "{}.mtingest-{}.tmp",
                row.destination,
                uuid::Uuid::new_v4().simple()
            );
            let file_start = Instant::now();
            let prog_cb = |val: serde_json::Value| {
                let bytes = val.get("bytes").and_then(|v| v.as_u64()).unwrap_or(0);
                let total = val
                    .get("total")
                    .and_then(|v| v.as_u64())
                    .unwrap_or(row.source_size);
                let dt = file_start.elapsed().as_secs_f64().max(0.001);
                let mb_s = (bytes as f64 / (1024.0 * 1024.0)) / dt;
                on_event(IngestEvent::FileProgress {
                    index: idx,
                    copied_bytes: bytes,
                    total_bytes: total,
                    speed_mb_s: mb_s,
                });
            };
            let ctl = CallControl::with_progress(cancel.clone(), &prog_cb);
            let res: Result<IngestCopyFileResponse, _> = self.backend.call::<IngestCopyFile>(
                &IngestCopyFileRequest {
                    source: row.source.clone(),
                    destination: row.destination.clone(),
                    temporary: tmp_path,
                    backup: None,
                    replacing: false,
                    expected_size: row.source_size,
                    expected_last_write_ticks: None,
                    source_identity: None,
                    published_identity: None,
                    original_digest: None,
                    chunk_bytes: 4 * 1024 * 1024,
                },
                &ctl,
            );
            match res {
                Ok(resp) => {
                    row.state = resp.outcome.clone();
                    row.error = resp.error.clone();
                    row.copied_bytes = resp.copied_bytes;
                    copied_total_bytes = copied_total_bytes.saturating_add(resp.copied_bytes);
                    if resp.elapsed_ms > 0.5 {
                        let mb_s = (resp.copied_bytes as f64 / (1024.0 * 1024.0))
                            / (resp.elapsed_ms / 1000.0);
                        peak_mb_s = peak_mb_s.max(mb_s);
                    }
                    if resp.outcome == "Cancelled" {
                        cancelled = true;
                    }
                }
                Err(mt_backend::BackendError::Cancelled { .. }) => {
                    row.state = "Cancelled".to_string();
                    cancelled = true;
                }
                Err(e) => {
                    row.state = "Failed".to_string();
                    row.error = e.to_string();
                }
            }
            on_event(IngestEvent::FileDone {
                index: idx,
                state: row.state.clone(),
                error: row.error.clone(),
                copied_bytes: row.copied_bytes,
            });
        }

        // 写收卡清单 JSON（`收卡记录-<timestamp>.json`）
        let ts = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_secs())
            .unwrap_or(0);
        let manifest_dir = self.platform.paths.app_folder.join("ingest");
        let _ = std::fs::create_dir_all(&manifest_dir);
        let manifest_path = manifest_dir
            .join(format!("收卡记录-{ts}.json"))
            .to_string_lossy()
            .into_owned();
        let manifest_tmp = format!("{manifest_path}.tmp");
        let manifest_json = serde_json::json!({
            "SchemaVersion": 7,
            "Id": uuid::Uuid::new_v4().to_string(),
            "SourceRoot": source_root,
            "Destination": dest_dir,
            "StartedAt": ts.to_string(),
            "CopyXml": copy_xml,
            "SkippedXml": scan.skipped_xml,
            "SkippedThumbnails": scan.skipped_thumbnails,
            "SkippedSystem": scan.skipped_system,
            "Files": rows.iter().map(|r| serde_json::json!({
                "RelativePath": r.relative_path,
                "Source": r.source,
                "Destination": r.destination,
                "SourceSize": r.source_size,
                "State": r.state,
                "Error": r.error,
            })).collect::<Vec<_>>(),
        })
        .to_string();
        let _ = self.backend.call::<IngestManifestWrite>(
            &IngestManifestWriteRequest {
                path: manifest_path.clone(),
                temporary: manifest_tmp,
                content: manifest_json,
                replace: true,
            },
            &CallControl::new(),
        );

        let elapsed_secs = started.elapsed().as_secs_f64().max(0.001);
        let avg_mb_s = (copied_total_bytes as f64 / (1024.0 * 1024.0)) / elapsed_secs;
        let copied_count = rows
            .iter()
            .filter(|r| r.state == "Copied" || r.state == "Verified")
            .count();
        let failed_count = rows
            .iter()
            .filter(|r| r.state == "Failed" || r.state == "Conflict")
            .count();

        Ok(IngestSessionSummary {
            destination_dir: dest_dir.to_string(),
            manifest_path,
            source_root: source_root.to_string(),
            copied_count,
            failed_count,
            skipped_xml: scan.skipped_xml,
            skipped_thumbnails: scan.skipped_thumbnails,
            skipped_system: scan.skipped_system,
            total_bytes: copied_total_bytes,
            elapsed_secs,
            avg_mb_s,
            peak_mb_s: peak_mb_s.max(avg_mb_s),
            cancelled,
            files: rows,
        })
    }

    pub fn verify_files(
        &self,
        files: &mut [IngestFileRow],
        cancel: CancelToken,
        on_event: &(dyn Fn(IngestEvent) + Send + Sync),
    ) -> (usize, usize) {
        on_event(IngestEvent::Phase("校验中".to_string()));
        let mut passed_n = 0usize;
        let mut failed_n = 0usize;
        for (idx, row) in files.iter_mut().enumerate() {
            if cancel.status() != 0 {
                break;
            }
            if row.state != "Copied" && row.state != "Verified" {
                continue;
            }
            let res: Result<IngestVerifyFileResponse, _> = self.backend.call::<IngestVerifyFile>(
                &IngestVerifyFileRequest {
                    source_path: row.source.clone(),
                    destination_path: row.destination.clone(),
                    source_identity: None,
                    destination_identity: None,
                    check_source_identity: None,
                    check_destination_identity: None,
                    expected_source_last_write: None,
                },
                &CallControl::with_cancel(cancel.clone()),
            );
            match res {
                Ok(v) => {
                    row.source_sha256 = v.source_hash.clone();
                    row.destination_sha256 = v.destination_hash.clone();
                    if v.passed {
                        row.state = "Verified".to_string();
                        row.error.clear();
                        passed_n += 1;
                    } else {
                        row.state = "Failed".to_string();
                        row.error = if v.error.is_empty() {
                            "SHA-256 校验不一致".to_string()
                        } else {
                            v.error
                        };
                        failed_n += 1;
                    }
                    on_event(IngestEvent::VerifyDone {
                        index: idx,
                        passed: v.passed,
                        source_hash: row.source_sha256.clone(),
                        dest_hash: row.destination_sha256.clone(),
                        error: row.error.clone(),
                    });
                }
                Err(mt_backend::BackendError::Cancelled { .. }) => break,
                Err(e) => {
                    row.state = "Failed".to_string();
                    row.error = e.to_string();
                    failed_n += 1;
                    on_event(IngestEvent::VerifyDone {
                        index: idx,
                        passed: false,
                        source_hash: String::new(),
                        dest_hash: String::new(),
                        error: row.error.clone(),
                    });
                }
            }
        }
        (passed_n, failed_n)
    }

    pub fn retry_single_file(
        &self,
        row: &mut IngestFileRow,
        cancel: CancelToken,
    ) -> Result<(), String> {
        let tmp_path = format!(
            "{}.mtretry-{}.tmp",
            row.destination,
            uuid::Uuid::new_v4().simple()
        );
        let resp = self
            .backend
            .call::<IngestCopyFile>(
                &IngestCopyFileRequest {
                    source: row.source.clone(),
                    destination: row.destination.clone(),
                    temporary: tmp_path,
                    backup: None,
                    replacing: true,
                    expected_size: row.source_size,
                    expected_last_write_ticks: None,
                    source_identity: None,
                    published_identity: None,
                    original_digest: None,
                    chunk_bytes: 4 * 1024 * 1024,
                },
                &CallControl::with_cancel(cancel),
            )
            .map_err(|e| e.to_string())?;
        row.state = resp.outcome;
        row.error = resp.error;
        row.copied_bytes = resp.copied_bytes;
        Ok(())
    }

    pub fn load_latest_manifest(&self) -> Result<Option<IngestManifestLoadResponse>, String> {
        let dirs = [
            self.platform.paths.app_folder.join("ingest"),
            self.platform.paths.app_folder.clone(),
        ];
        let mut latest: Option<PathBuf> = None;
        for d in dirs {
            if let Ok(rd) = std::fs::read_dir(d) {
                for entry in rd.flatten() {
                    let p = entry.path();
                    if let Some(name) = p.file_name().and_then(|s| s.to_str())
                        && name.starts_with("收卡记录-")
                        && name.ends_with(".json")
                        && latest.as_ref().is_none_or(|prev| {
                            prev.file_name().unwrap_or_default() < p.file_name().unwrap_or_default()
                        })
                    {
                        latest = Some(p);
                    }
                }
            }
        }
        let Some(path) = latest else {
            return Ok(None);
        };
        let loaded = self
            .backend
            .call::<IngestManifestLoad>(
                &IngestManifestLoadRequest {
                    path: path.to_string_lossy().into_owned(),
                    data_directory: self
                        .platform
                        .paths
                        .app_folder
                        .to_string_lossy()
                        .into_owned(),
                    sorter_state_root: self
                        .platform
                        .paths
                        .app_folder
                        .join("sorter")
                        .to_string_lossy()
                        .into_owned(),
                },
                &CallControl::new(),
            )
            .map_err(|e| format!("读取收卡记录失败：{e}"))?;
        Ok(Some(loaded))
    }

    pub fn manifest_files_to_rows(files: &[IngestManifestFile]) -> Vec<IngestFileRow> {
        files
            .iter()
            .filter(|f| !f.is_directory)
            .map(|f| IngestFileRow {
                relative_path: f.relative_path.clone(),
                source: f.source.clone(),
                destination: if f.published_path.is_empty() {
                    f.destination.clone()
                } else {
                    f.published_path.clone()
                },
                source_size: f.source_size.max(0) as u64,
                copied_bytes: f.destination_size.max(0) as u64,
                state: f.state.clone(),
                error: if !f.error.is_empty() {
                    f.error.clone()
                } else {
                    f.sort_error.clone()
                },
                source_sha256: f.source_sha256.clone(),
                destination_sha256: f.destination_sha256.clone(),
            })
            .collect()
    }
}
