use crate::SettingsService;
use crate::format_convert::now_iso8601_utc8;
use mt_backend::{Backend, BackendExt as _, CallControl, CancelToken};
use mt_contract::ingest::{
    IngestCopyFile, IngestCopyFileRequest, IngestCopyFileResponse, IngestCopyParallelism,
    IngestCopyParallelismRequest, IngestCopyPlan, IngestCopyPlanItem, IngestCopyPlanRequest,
    IngestExtractRootRequest, IngestManifestFile, IngestManifestLoad, IngestManifestLoadRequest,
    IngestManifestLoadResponse, IngestManifestWrite, IngestManifestWriteRequest, IngestScan,
    IngestScanRequest, IngestScanResponse, IngestSuffixExtractRoot, IngestSuffixRequest,
    IngestSuffixResolve, IngestSuffixResolveRequest, IngestSuffixSanitize, IngestVerifyFile,
    IngestVerifyFileRequest, IngestVerifyFileResponse,
};
use mt_contract::settings::{IngestTemplateResolve, IngestTemplateResolveRequest};
use mt_platform::{PlatformBundle, RemovableDriveInfo};
use serde_json::{Value, json};
use std::fs;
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

#[derive(Debug, Clone, Default)]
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
    pub file_id: String,
    pub source_last_write_ticks: i64,
    pub source_identity: String,
    pub published_identity: String,
    pub destination_creation_ticks: i64,
    pub destination_last_write_ticks: i64,
    pub destination_attributes: u32,
    pub corrupt_backup: String,
    pub is_directory: bool,
    pub read_only: bool,
    pub manifest_path: String,
}

impl IngestFileRow {
    pub fn can_retry(&self) -> bool {
        !self.read_only
            && !self.is_directory
            && matches!(
                self.state.as_str(),
                "Failed" | "Cancelled" | "Conflict" | "Corrupt" | "Missing"
            )
    }

    pub fn can_verify(&self) -> bool {
        !self.read_only && matches!(self.state.as_str(), "Copied" | "Verified" | "Corrupt")
    }

    fn record(&self) -> Value {
        let published = !self.published_identity.is_empty();
        json!({
            "FileId": self.file_id, "RelativePath": self.relative_path,
            "Source": self.source, "SourceSize": self.source_size,
            "SourceLastWriteTimeUtcTicks": self.source_last_write_ticks,
            "SourceIdentity": self.source_identity, "IsDirectory": self.is_directory,
            "Destination": self.destination, "CopyDestination": self.destination,
            "PublishedIdentity": self.published_identity,
            "PublishedPath": if published { self.destination.as_str() } else { "" },
            "FinalPaths": if published { vec![&self.destination] } else { Vec::new() },
            "BoundManifests": [], "SortCandidates": [],
            "DestinationSize": self.copied_bytes,
            "DestinationCreationTimeUtcTicks": self.destination_creation_ticks,
            "DestinationLastWriteTimeUtcTicks": self.destination_last_write_ticks,
            "DestinationAttributes": self.destination_attributes,
            "SourceSha256": self.source_sha256, "DestinationSha256": self.destination_sha256,
            "CorruptBackup": self.corrupt_backup, "State": self.state, "Error": self.error,
        })
    }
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

    pub fn remember_destination(
        &self,
        settings: &SettingsService,
        picked: &str,
    ) -> Result<(String, Option<String>), String> {
        self.validate_path(Path::new(picked))?;
        let (root, one_off) = self.extract_root(picked);
        self.validate_path(Path::new(&root))?;
        let mut doc = settings.snapshot();
        doc.set_ingest_root(&root);
        let saved = settings.commit(doc)?;
        Ok((saved.ingest_root(), one_off))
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
                    year: year % 100,
                    month: month as i32,
                    day: day as i32,
                    project: if custom.is_none() {
                        suffix.to_string()
                    } else {
                        String::new()
                    },
                },
                &CallControl::new(),
            )
            .map(|r| r.path)
            .unwrap_or_else(|err| {
                if !err.to_string().starts_with("未知后端操作") {
                    return String::new();
                }
                let yy = year % 100;
                Path::new(root)
                    .join(format!("{yy:02}{month:02}"))
                    .join(format!("{yy:02}{month:02}{day:02}"))
                    .to_string_lossy()
                    .into_owned()
            });
        if custom.is_none() || auto.is_empty() {
            return auto;
        }
        self.backend
            .call::<IngestSuffixResolve>(
                &IngestSuffixResolveRequest {
                    automatic: auto,
                    custom: custom.map(ToString::to_string),
                    suffix: (!suffix.trim().is_empty()).then(|| suffix.trim().to_string()),
                },
                &CallControl::new(),
            )
            .map(|r| r.final_path)
            .unwrap_or_default()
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

    fn validate_path(&self, path: &Path) -> Result<(), String> {
        if !path.is_absolute()
            || path
                .components()
                .any(|c| c == std::path::Component::ParentDir)
        {
            return Err(format!("收卡路径无效：{}", path.display()));
        }
        if let Some(root) = &self.platform.paths.test_root
            && !path.starts_with(root)
        {
            return Err("收卡路径超出隔离目录".into());
        }
        for parent in path.ancestors() {
            if parent.parent().is_none() {
                break;
            }
            let meta = match fs::symlink_metadata(parent) {
                Ok(meta) => meta,
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => continue,
                Err(e) => return Err(e.to_string()),
            };
            #[cfg(windows)]
            let linked = std::os::windows::fs::MetadataExt::file_attributes(&meta) & 0x400 != 0;
            #[cfg(not(windows))]
            let linked = meta.is_symlink();
            if linked {
                return Err(format!("收卡路径包含重解析点：{}", parent.display()));
            }
        }
        Ok(())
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
        let started_at = now_iso8601_utc8();
        let stamp = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map_err(|e| e.to_string())?
            .as_nanos();
        let manifest_dir = self.platform.paths.app_folder.join("ingest");
        self.validate_path(Path::new(source_root))?;
        self.validate_path(Path::new(dest_dir))?;
        self.validate_path(&manifest_dir)?;
        let source = PathBuf::from(source_root.to_lowercase());
        let dest = PathBuf::from(dest_dir.to_lowercase());
        let records = PathBuf::from(manifest_dir.to_string_lossy().to_lowercase());
        if dest.starts_with(&source)
            || source.starts_with(&dest)
            || records.starts_with(&source)
            || source.starts_with(&records)
        {
            return Err("源卡与目的地或记录目录不得相同或相互包含".into());
        }
        on_event(IngestEvent::Phase("枚举中".to_string()));
        let scan = self.scan_card(source_root, copy_xml, cancel.clone())?;
        if !scan.complete {
            let detail = scan
                .entries
                .iter()
                .find(|e| !e.error.is_empty())
                .map(|e| e.error.as_str())
                .unwrap_or_default();
            return Err(format!("源目录枚举不完整：{detail}"));
        }
        if scan.entries.is_empty() {
            return Err("源目录中没有需要拷贝的文件".into());
        }
        let id = uuid::Uuid::new_v4().simple().to_string();
        let manifest_path = manifest_dir
            .join(format!("收卡记录-{stamp}-{id}.json"))
            .to_string_lossy()
            .into_owned();
        let mut rows = Vec::with_capacity(scan.entries.len());
        for entry in scan.entries {
            // 与 WinUI 一致，保留源相对路径供回查，目标按文件名平铺。同名项由计划顺序处理。
            let name = Path::new(&entry.source).file_name().ok_or("源文件名无效")?;
            let destination = Path::new(dest_dir)
                .join(name)
                .to_string_lossy()
                .into_owned();
            rows.push(IngestFileRow {
                file_id: uuid::Uuid::new_v4().simple().to_string(),
                source_last_write_ticks: entry.source_last_write_ticks,
                source_size: entry.source_size.max(0) as u64,
                source: entry.source,
                relative_path: entry.relative_path,
                destination,
                state: entry.state,
                error: entry.error,
                is_directory: entry.is_directory,
                manifest_path: manifest_path.clone(),
                ..Default::default()
            });
        }
        on_event(IngestEvent::Scanned {
            total_files: rows.len(),
            total_bytes: rows.iter().map(|r| r.source_size).sum(),
            skipped_xml: scan.skipped_xml,
            skipped_thumbnails: scan.skipped_thumbnails,
            skipped_system: scan.skipped_system,
        });
        fs::create_dir_all(dest_dir).map_err(|e| format!("创建目标目录失败：{e}"))?;
        fs::create_dir_all(&manifest_dir).map_err(|e| format!("创建收卡记录目录失败：{e}"))?;
        let mut manifest = json!({
            "Version": 7, "Id": id, "SourceRoot": source_root, "StartedAt": started_at,
            "ExplicitDestination": dest_dir, "DateDirectories": [dest_dir], "SortManifestPaths": [],
            "Options": {"CopyXml": copy_xml, "CopyAndSort": false},
            "SkippedXml": scan.skipped_xml, "SkippedThumbnails": scan.skipped_thumbnails,
            "SkippedSystem": scan.skipped_system, "SkippedSystemUncountedDirectories": scan.skipped_system_uncounted_directories,
            "EnumerationComplete": true, "CopyFinished": false, "VerificationState": "NotStarted",
            "Files": rows.iter().map(IngestFileRow::record).collect::<Vec<_>>()
        });
        let seek_penalty = self.platform.drives.disk_seek_penalty(Path::new(dest_dir));
        let parallel = self
            .backend
            .call::<IngestCopyParallelism>(
                &IngestCopyParallelismRequest {
                    configured: 0,
                    incurs_seek_penalty: seek_penalty,
                },
                &CallControl::new(),
            )
            .map_err(|e| e.to_string())?
            .large
            .clamp(1, 8) as usize;
        let plan = self
            .backend
            .call::<IngestCopyPlan>(
                &IngestCopyPlanRequest {
                    items: rows
                        .iter()
                        .map(|r| IngestCopyPlanItem {
                            destination: r.destination.clone(),
                            source_size: r.source_size as i64,
                            is_directory: r.is_directory,
                            state: r.state.clone(),
                        })
                        .collect(),
                    small_threshold: 2 * 1024 * 1024,
                },
                &CallControl::new(),
            )
            .map_err(|e| e.to_string())?;
        // 首个文件发布前写计划，异常退出后，DLL 能将未完成项恢复为可重试。
        self.write_manifest(&manifest_path, &manifest, false)?;
        on_event(IngestEvent::Phase("拷贝中".to_string()));
        let mut peak_mb_s = 0.0_f64;
        let mut pending: Vec<_> = rows.iter_mut().enumerate().map(Some).collect();
        for (slots, concurrency) in [
            (plan.small, 4),
            (plan.large, parallel),
            (plan.sequential, 1),
        ] {
            // DLL 的槽号从 1 开始，每个槽只分配一次。线程完成后立即取下一项。
            let mut tasks = Vec::with_capacity(slots.len());
            for slot in slots {
                let task = slot
                    .checked_sub(1)
                    .and_then(|i| pending.get_mut(i))
                    .and_then(Option::take)
                    .ok_or("收卡计划槽号无效或重复")?;
                tasks.push(task);
            }
            let workers = concurrency.min(tasks.len());
            let queue = std::sync::Mutex::new(tasks.into_iter());
            std::thread::scope(|scope| {
                let mut handles = Vec::new();
                for _ in 0..workers {
                    handles.push(scope.spawn(|| {
                        let mut peak = 0.0_f64;
                        loop {
                            let next = queue.lock().expect("收卡队列锁").next();
                            let Some((idx, row)) = next else { break };
                            let speed = self.copy_one(idx, row, &cancel, on_event);
                            peak = peak.max(speed);
                        }
                        peak
                    }));
                }
                for handle in handles {
                    peak_mb_s = peak_mb_s.max(handle.join().expect("收卡任务异常退出"));
                }
            });
        }
        let cancelled = rows.iter().any(|r| r.state == "Cancelled");
        let copied_total_bytes = rows.iter().map(|r| r.copied_bytes).sum::<u64>();
        manifest["Cancelled"] = json!(cancelled);
        manifest["CopyFinished"] = json!(!cancelled);
        manifest["Files"] = Value::Array(rows.iter().map(IngestFileRow::record).collect());
        self.write_manifest(&manifest_path, &manifest, true)?;

        let elapsed_secs = started.elapsed().as_secs_f64().max(0.001);
        let avg_mb_s = (copied_total_bytes as f64 / (1024.0 * 1024.0)) / elapsed_secs;
        let copied_count = rows
            .iter()
            .filter(|r| r.state == "Copied" || r.state == "Verified")
            .count();
        let failed_count = rows
            .iter()
            .filter(|r| matches!(r.state.as_str(), "Failed" | "Conflict" | "Unsupported"))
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

    fn write_manifest(&self, path: &str, manifest: &Value, replace: bool) -> Result<(), String> {
        self.validate_path(Path::new(path))?;
        self.backend
            .call::<IngestManifestWrite>(
                &IngestManifestWriteRequest {
                    path: path.into(),
                    temporary: format!("{path}.{}.tmp", uuid::Uuid::new_v4().simple()),
                    content: manifest.to_string(),
                    replace,
                },
                &CallControl::new(),
            )
            .map_err(|e| format!("保存收卡清单失败：{e}"))?;
        Ok(())
    }

    fn update_manifest(&self, rows: &[IngestFileRow], verification: &str) -> Result<(), String> {
        let Some(first) = rows.first() else {
            return Ok(());
        };
        let path = Path::new(&first.manifest_path);
        if path.parent() != Some(self.platform.paths.app_folder.join("ingest").as_path()) {
            return Err("无法确认收卡清单归属".into());
        }
        self.validate_path(path)?;
        let mut manifest: Value =
            serde_json::from_slice(&fs::read(path).map_err(|e| e.to_string())?)
                .map_err(|e| e.to_string())?;
        let files = manifest["Files"].as_array_mut().ok_or("清单缺少文件条目")?;
        let mut updates: std::collections::HashMap<_, _> =
            rows.iter().map(|r| (r.file_id.as_str(), r)).collect();
        for file in files.iter_mut() {
            if let Some(row) = file["FileId"].as_str().and_then(|id| updates.remove(id)) {
                if row.read_only
                    || file["Source"] != row.source
                    || file["Destination"] != row.destination
                {
                    return Err("收卡条目已变化，请重新载入清单".into());
                }
                let record = row.record();
                for (key, value) in record.as_object().expect("收卡条目对象") {
                    file[key] = value.clone();
                }
            }
        }
        if !updates.is_empty() {
            return Err("文件与收卡清单不匹配".into());
        }
        let finished = files.iter().all(|f| {
            !matches!(
                f["State"].as_str(),
                Some("Cancelled" | "Pending" | "Copying")
            )
        });
        manifest["CopyFinished"] = json!(finished);
        manifest["VerificationState"] = json!(verification);
        self.write_manifest(&first.manifest_path, &manifest, true)
    }

    fn copy_one(
        &self,
        index: usize,
        row: &mut IngestFileRow,
        cancel: &CancelToken,
        on_event: &(dyn Fn(IngestEvent) + Send + Sync),
    ) -> f64 {
        on_event(IngestEvent::FileStarted {
            index,
            relative_path: row.relative_path.clone(),
            size: row.source_size,
        });
        let start = Instant::now();
        let progress = |v: Value| {
            let bytes = v["bytes"].as_u64().unwrap_or_default();
            on_event(IngestEvent::FileProgress {
                index,
                copied_bytes: bytes,
                total_bytes: row.source_size,
                speed_mb_s: bytes as f64
                    / (1024.0 * 1024.0)
                    / start.elapsed().as_secs_f64().max(0.001),
            });
        };
        let replacing = row.state == "Corrupt";
        let temp_id = uuid::Uuid::new_v4().simple();
        let request = IngestCopyFileRequest {
            source: row.source.clone(),
            destination: row.destination.clone(),
            temporary: format!("{}.mtingest-{temp_id}.tmp", row.destination),
            backup: replacing.then(|| format!("{}.corrupt-{temp_id}.bak", row.destination)),
            replacing,
            expected_size: row.source_size,
            expected_last_write_ticks: Some(row.source_last_write_ticks),
            source_identity: Some(row.source_identity.clone()),
            published_identity: replacing.then(|| row.published_identity.clone()),
            original_digest: replacing.then(|| row.destination_sha256.clone()),
            chunk_bytes: 4 * 1024 * 1024,
        };
        let result: Result<IngestCopyFileResponse, _> = self.backend.call::<IngestCopyFile>(
            &request,
            &CallControl::with_progress(cancel.clone(), &progress),
        );
        let mut speed = 0.0;
        match result {
            Ok(resp) if resp.outcome == "Copied" => {
                row.state = resp.outcome;
                row.error.clear();
                row.source_identity = resp.source_identity;
                row.published_identity = resp.published_identity;
                row.destination_creation_ticks = resp.destination_creation_ticks;
                row.destination_last_write_ticks = resp.destination_last_write_ticks;
                row.destination_attributes = resp.destination_attributes;
                row.copied_bytes = resp.destination_size;
                row.corrupt_backup = resp.backup_path;
                row.source_sha256.clear();
                row.destination_sha256.clear();
                if resp.elapsed_ms > 0.5 {
                    speed =
                        resp.copied_bytes as f64 / (1024.0 * 1024.0) / (resp.elapsed_ms / 1000.0);
                }
            }
            Ok(resp) => {
                if !replacing {
                    row.state = match resp.outcome.as_str() {
                        "Conflict" | "Cancelled" => resp.outcome,
                        _ => "Failed".into(),
                    };
                }
                row.error = if !resp.error.is_empty() {
                    resp.error
                } else if cancel.is_cancelled() {
                    "已取消拷贝".into()
                } else {
                    "拷贝未完成".into()
                };
            }
            Err(e) => {
                if !replacing {
                    row.state = if cancel.is_cancelled() {
                        "Cancelled"
                    } else {
                        "Failed"
                    }
                    .into();
                }
                row.error = e.to_string();
            }
        }
        on_event(IngestEvent::FileDone {
            index,
            state: row.state.clone(),
            error: row.error.clone(),
            copied_bytes: row.copied_bytes,
        });
        speed
    }

    pub fn verify_session(
        &self,
        files: &mut [IngestFileRow],
        cancel: CancelToken,
        on_event: &(dyn Fn(IngestEvent) + Send + Sync),
    ) -> Result<(usize, usize), String> {
        if files.is_empty() || !files.iter().all(IngestFileRow::can_verify) {
            return Err("本批文件未完整拷入或清单只读，无法校验".into());
        }
        let (passed, failed) = self.verify_files(files, cancel.clone(), on_event);
        let state = if cancel.status() != 0 || passed + failed < files.len() {
            "Incomplete"
        } else if failed > 0 {
            "Failed"
        } else {
            "Passed"
        };
        self.update_manifest(files, state)?;
        if state == "Incomplete" {
            return Err("校验中断，尚未全部校验".into());
        }
        Ok((passed, failed))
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
            if !row.can_verify() {
                continue;
            }
            let res: Result<IngestVerifyFileResponse, _> = self.backend.call::<IngestVerifyFile>(
                &IngestVerifyFileRequest {
                    source_path: row.source.clone(),
                    destination_path: row.destination.clone(),
                    source_identity: Some(row.source_identity.clone()),
                    destination_identity: Some(row.published_identity.clone()),
                    check_source_identity: None,
                    check_destination_identity: None,
                    expected_source_last_write: Some(row.source_last_write_ticks),
                },
                &CallControl::with_cancel(cancel.clone()),
            );
            match res {
                Ok(v) if v.error == "cancelled" => break,
                Ok(v) => {
                    row.source_sha256 = v.source_hash.clone();
                    row.destination_sha256 = v.destination_hash.clone();
                    if v.passed {
                        row.state = "Verified".to_string();
                        row.destination_creation_ticks = v.destination_creation_ticks;
                        row.destination_last_write_ticks = v.destination_last_write_ticks;
                        row.destination_attributes = v.destination_attributes;
                        row.error.clear();
                        passed_n += 1;
                    } else {
                        row.state = if v.missing {
                            "Missing"
                        } else if !v.destination_hash.is_empty() {
                            "Corrupt"
                        } else {
                            "Copied"
                        }
                        .into();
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
                    row.state = "Copied".to_string();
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
        if !row.can_retry() {
            return Err("本项不可重拷".into());
        }
        self.validate_path(Path::new(&row.source))?;
        self.validate_path(Path::new(&row.destination))?;
        if row.state == "Corrupt"
            && (row.published_identity.is_empty() || row.destination_sha256.len() != 64)
        {
            return Err("请重新校验，无法确认坏副本归属".into());
        }
        self.copy_one(0, row, &cancel, &|_| {});
        if row.state != "Copied" {
            return Err(row.error.clone());
        }
        self.update_manifest(std::slice::from_ref(row), "NotStarted")
    }

    pub fn load_latest_manifest(&self) -> Result<Option<IngestManifestLoadResponse>, String> {
        let dir = self.platform.paths.app_folder.join("ingest");
        let mut latest: Option<(String, PathBuf)> = None;
        for folder in [&dir, &self.platform.paths.app_folder] {
            self.validate_path(folder)?;
            let entries = match fs::read_dir(folder) {
                Ok(entries) => entries,
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => continue,
                Err(e) => return Err(e.to_string()),
            };
            for entry in entries {
                let entry = entry.map_err(|e| e.to_string())?;
                let name = entry.file_name();
                let name = name.to_string_lossy();
                if !name.starts_with("收卡记录-") || !name.ends_with(".json") {
                    continue;
                }
                let path = entry.path();
                self.validate_path(&path)?;
                let record: Value =
                    serde_json::from_slice(&fs::read(&path).map_err(|e| e.to_string())?)
                        .map_err(|e| format!("收卡清单损坏：{e}"))?;
                let started = record["StartedAt"].as_str().ok_or("收卡清单缺少开始时间")?;
                // 旧 GPUI 以 Unix 秒写入，名称和时间均不含毫秒。优先按批次开始时间，重保存不能改变顺序。
                let key = if let Ok(seconds) = started.parse::<u64>() {
                    format!("{seconds:010}")
                } else {
                    started.to_owned()
                };
                if latest
                    .as_ref()
                    .is_none_or(|(time, prev)| (&key, &path) > (time, prev))
                {
                    latest = Some((key, path));
                }
            }
        }
        let Some((_, path)) = latest else {
            return Ok(None);
        };
        self.backend
            .call::<IngestManifestLoad>(
                &IngestManifestLoadRequest {
                    path: path.to_string_lossy().into_owned(),
                    data_directory: dir.to_string_lossy().into_owned(),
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
            .map(Some)
            .map_err(|e| format!("读取收卡记录失败：{e}"))
    }

    pub fn manifest_to_rows(manifest: &IngestManifestLoadResponse) -> Vec<IngestFileRow> {
        let mut rows = Self::manifest_files_to_rows(&manifest.files);
        for row in &mut rows {
            row.manifest_path = manifest.manifest_path.clone();
            row.read_only |= manifest.read_only
                || !manifest.owned
                || manifest.source_changed
                || !manifest.enumeration_complete
                || !manifest.location_error.is_empty()
                || !manifest.sort_projection_error.is_empty()
                || !manifest.error.is_empty();
        }
        rows
    }

    pub fn manifest_files_to_rows(files: &[IngestManifestFile]) -> Vec<IngestFileRow> {
        files
            .iter()
            .map(|f| IngestFileRow {
                file_id: f.file_id.clone(),
                relative_path: f.relative_path.clone(),
                source: f.source.clone(),
                destination: f.destination.clone(),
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
                source_last_write_ticks: f.source_last_write_time_utc_ticks,
                source_identity: f.source_identity.clone(),
                published_identity: f.published_identity.clone(),
                destination_creation_ticks: f.destination_creation_time_utc_ticks,
                destination_last_write_ticks: f.destination_last_write_time_utc_ticks,
                destination_attributes: f.destination_attributes,
                corrupt_backup: f.corrupt_backup.clone(),
                is_directory: f.is_directory,
                read_only: f.file_id.is_empty()
                    || f.final_paths.len() > 1
                    || f.copy_destination != f.destination
                    || (!f.published_path.is_empty() && f.published_path != f.destination)
                    || (f.state == "Corrupt" && !f.repairable_paths.contains(&f.destination)),
                manifest_path: String::new(),
            })
            .collect()
    }
}
