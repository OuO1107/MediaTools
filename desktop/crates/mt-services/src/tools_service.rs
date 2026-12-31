use crate::settings_service::SettingsDocument;
use flate2::read::DeflateDecoder;
use mt_backend::{Backend, BackendExt as _, CallControl};
use mt_contract::tools::{
    CommonToolLocate, CommonToolLocateRequest, ToolsInstallBegin, ToolsInstallBeginRequest,
    ToolsInstallCommit, ToolsInstallCommitRequest, ToolsLocateFind, ToolsLocateFindRequest,
    ToolsLocateFolder, ToolsLocateFolderRequest, ToolsLocateSystemFolders,
};
use mt_contract::updates::{
    UpdatesAssetsSelect, UpdatesAssetsSelectRequest, UpdatesAtomCandidates,
    UpdatesAtomCandidatesRequest, UpdatesCheckDecide, UpdatesCheckDecideRequest,
    UpdatesPageInspect, UpdatesPageInspectRequest,
};
use mt_platform::PlatformBundle;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use sha2::{Digest, Sha256};
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::sync::Arc;

const EXTERNAL_TOOLS_JSON: &str =
    include_str!("../../../../winui/src/MediaTools.Services/ExternalTools.json");
const RELEASES_ATOM_URL: &str = "https://github.com/OuO1107/MediaTools/releases.atom";
const MAX_TOOL_DOWNLOAD_BYTES: u64 = 256 * 1024 * 1024;

#[derive(Debug, Clone, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CompanionToolFile {
    pub file_name: String,
    pub entry_path: String,
    pub file_sha256: String,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ExternalToolDef {
    pub id: String,
    pub display_name: String,
    pub kind: String,
    pub version: String,
    pub file_name: String,
    #[serde(default)]
    pub alternate_file_names: Vec<String>,
    pub download_url: String,
    #[serde(default)]
    pub official_url: String,
    #[serde(default)]
    pub entry_path: Option<String>,
    #[serde(default)]
    pub range_offset: Option<u64>,
    #[serde(default)]
    pub range_length: Option<u64>,
    #[serde(default)]
    pub compression_method: Option<u16>,
    #[serde(default)]
    pub package_sha256: Option<String>,
    #[serde(default)]
    pub file_sha256: Option<String>,
    #[serde(default)]
    pub companion_files: Vec<CompanionToolFile>,
}

#[derive(Debug, Clone)]
pub struct ToolRuntimeStatus {
    pub def: ExternalToolDef,
    pub ready: bool,
    pub path: Option<String>,
    pub detected_version: Option<String>,
    pub feedback: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum UpdateCheckState {
    UpToDate,
    Available,
    Error,
}

#[derive(Debug, Clone)]
pub struct UpdateCheckResult {
    pub state: UpdateCheckState,
    pub message: String,
    pub latest_version: Option<String>,
    pub release_tag: Option<String>,
    pub notes: String,
    pub download_uri: Option<String>,
    pub checksums_uri: Option<String>,
    pub checked_at: String,
}

pub struct ToolsService {
    backend: Arc<dyn Backend>,
    platform: PlatformBundle,
    raw_tools: Vec<Value>,
    defs: Vec<ExternalToolDef>,
}

impl ToolsService {
    pub fn new(backend: Arc<dyn Backend>, platform: PlatformBundle) -> Self {
        let root: Value = serde_json::from_str(EXTERNAL_TOOLS_JSON).unwrap_or(Value::Null);
        let raw_tools = root
            .get("tools")
            .and_then(Value::as_array)
            .cloned()
            .unwrap_or_default();
        let defs: Vec<ExternalToolDef> = raw_tools
            .iter()
            .filter_map(|v| serde_json::from_value::<ExternalToolDef>(v.clone()).ok())
            .collect();
        Self {
            backend,
            platform,
            raw_tools,
            defs,
        }
    }

    pub fn definitions(&self) -> &[ExternalToolDef] {
        &self.defs
    }

    pub fn probe_all(&self, settings: &SettingsDocument) -> Vec<ToolRuntimeStatus> {
        self.defs
            .iter()
            .map(|def| self.probe_one(&def.id, &settings.tool_path(&def.id)))
            .collect()
    }

    pub fn probe_one(&self, tool_id: &str, configured_path: &str) -> ToolRuntimeStatus {
        let Some((idx, def)) = self
            .defs
            .iter()
            .enumerate()
            .find(|(_, d)| d.id.eq_ignore_ascii_case(tool_id))
        else {
            return ToolRuntimeStatus {
                def: ExternalToolDef {
                    id: tool_id.to_string(),
                    display_name: tool_id.to_string(),
                    kind: "executable".to_string(),
                    version: String::new(),
                    file_name: String::new(),
                    alternate_file_names: Vec::new(),
                    download_url: String::new(),
                    official_url: String::new(),
                    entry_path: None,
                    range_offset: None,
                    range_length: None,
                    compression_method: None,
                    package_sha256: None,
                    file_sha256: None,
                    companion_files: Vec::new(),
                },
                ready: false,
                path: None,
                detected_version: None,
                feedback: Some("未知外部工具".into()),
            };
        };

        let raw_tool = self.raw_tools[idx].clone();
        let configured = if configured_path.trim().is_empty() {
            None
        } else {
            Some(configured_path.trim().to_string())
        };

        let host = mt_platform::ToolHostEnvironment::capture();
        let located = self
            .backend
            .call::<ToolsLocateFind>(
                &ToolsLocateFindRequest {
                    tool: raw_tool,
                    configured_path: configured.clone(),
                    base_directory: self
                        .platform
                        .paths
                        .base_directory
                        .to_string_lossy()
                        .into_owned(),
                    dependency_cache_candidates: self.platform.paths.dependency_cache_candidates(),
                    system_folders: ToolsLocateSystemFolders {
                        program_files: host.system_folders.program_files,
                        program_files_x86: host.system_folders.program_files_x86,
                        local_application_data: host.system_folders.local_application_data,
                        user_profile: host.system_folders.user_profile,
                        common_application_data: host.system_folders.common_application_data,
                        application_data: host.system_folders.application_data,
                    },
                    path_env: host.path_env,
                    loaded_runtime_module: host.loaded_runtime_module,
                    xaml_module_path: host.xaml_module_path,
                },
                &CallControl::new(),
            )
            .ok()
            .filter(|r| r.status == "ok")
            .and_then(|r| r.path)
            .or_else(|| {
                // 轻量回退：检查已配置路径是否直接存在
                configured.filter(|p| Path::new(p).is_file())
            });

        let mut detected_version = None;
        if let Some(ref found_path) = located
            && matches!(def.kind.as_str(), "range-entry" | "executable")
            && let Ok(probe) = self.backend.call::<CommonToolLocate>(
                &CommonToolLocateRequest {
                    exe: def.file_name.clone(),
                    configured: Some(found_path.clone()),
                    tools_folder: self
                        .platform
                        .paths
                        .dependencies_folder
                        .to_string_lossy()
                        .into_owned(),
                    search_path: false,
                    probe_version: true,
                },
                &CallControl::new(),
            )
        {
            detected_version = probe.version;
        }

        let ready = located.as_deref().is_some_and(|p| Path::new(p).is_file());
        ToolRuntimeStatus {
            def: def.clone(),
            ready,
            path: located,
            detected_version,
            feedback: None,
        }
    }

    pub fn scan_folder(&self, tool_id: &str, folder: &Path) -> Result<String, String> {
        let Some(idx) = self
            .defs
            .iter()
            .position(|d| d.id.eq_ignore_ascii_case(tool_id))
        else {
            return Err(format!("未知工具：{tool_id}"));
        };
        let resp = self
            .backend
            .call::<ToolsLocateFolder>(
                &ToolsLocateFolderRequest {
                    tool: self.raw_tools[idx].clone(),
                    folder: folder.to_string_lossy().into_owned(),
                },
                &CallControl::new(),
            )
            .map_err(|e| e.to_string())?;
        if resp.status == "ok"
            && let Some(path) = resp.path
        {
            return Ok(path);
        }
        Err(resp
            .message
            .unwrap_or_else(|| format!("在所选目录中未找到 {}", self.defs[idx].file_name)))
    }

    /// 真实下载、校验 SHA-256 并解压安装外部工具（支持 range-entry / model / zip / 7z）。
    pub fn download_and_install(
        &self,
        tool_id: &str,
        on_progress: &(dyn Fn(u64, Option<u64>, &str) + Send + Sync),
        is_cancelled: &(dyn Fn() -> bool + Send + Sync),
    ) -> Result<String, String> {
        if self.platform.paths.is_isolated() {
            return Err("测试隔离模式下禁用联网下载工具。".to_string());
        }
        let Some(idx) = self
            .defs
            .iter()
            .position(|d| d.id.eq_ignore_ascii_case(tool_id))
        else {
            return Err(format!("未知工具：{tool_id}"));
        };
        let def = &self.defs[idx];
        let raw_tool = self.raw_tools[idx].clone();
        let cache_root = self
            .platform
            .paths
            .dependencies_folder
            .to_string_lossy()
            .into_owned();

        let begin = self
            .backend
            .call::<ToolsInstallBegin>(
                &ToolsInstallBeginRequest {
                    tool: raw_tool.clone(),
                    cache_root: cache_root.clone(),
                },
                &CallControl::new(),
            )
            .map_err(|e| e.to_string())?;

        if begin.status != "ok" {
            return Err(begin
                .message
                .unwrap_or_else(|| "准备下载目录失败".to_string()));
        }
        if begin.action.as_deref() == Some("reuse")
            && let Some(existing) = begin.path.or(begin.target_path.clone())
        {
            return Ok(existing);
        }

        let target_path = begin.target_path.unwrap_or_else(|| {
            format!(
                "{cache_root}\\{}\\{}\\{}",
                def.id, def.version, def.file_name
            )
        });
        let part_path = begin
            .part_path
            .unwrap_or_else(|| format!("{target_path}.{}.part", uuid::Uuid::new_v4()));
        let pkg_path = begin
            .package_path
            .unwrap_or_else(|| format!("{target_path}.{}.pkg", uuid::Uuid::new_v4()));

        on_progress(0, None, "正在连接下载源…");

        match def.kind.as_str() {
            "range-entry" => {
                let offset = def
                    .range_offset
                    .ok_or_else(|| "清单缺少 rangeOffset".to_string())?;
                let len = def
                    .range_length
                    .ok_or_else(|| "清单缺少 rangeLength".to_string())?;
                let end = offset + len.saturating_sub(1);
                let raw_part = PathBuf::from(&pkg_path);
                self.platform.http.download_to_file(
                    &def.download_url,
                    &raw_part,
                    Some((offset, end)),
                    MAX_TOOL_DOWNLOAD_BYTES,
                    &|got, total| on_progress(got, total, "正在下载组件…"),
                    is_cancelled,
                )?;
                let method = def.compression_method.unwrap_or(0);
                if method == 8 {
                    let raw_file = std::fs::File::open(&raw_part)
                        .map_err(|e| format!("读取压缩分片失败：{e}"))?;
                    let mut dec = DeflateDecoder::new(raw_file);
                    let mut out_file = std::fs::File::create(&part_path)
                        .map_err(|e| format!("创建目标文件失败：{e}"))?;
                    std::io::copy(&mut dec, &mut out_file)
                        .map_err(|e| format!("解压 Deflate 流失败：{e}"))?;
                } else {
                    std::fs::rename(&raw_part, &part_path)
                        .map_err(|e| format!("移动下载文件失败：{e}"))?;
                }
                let _ = std::fs::remove_file(&raw_part);
            }
            "model" => {
                self.platform.http.download_to_file(
                    &def.download_url,
                    Path::new(&part_path),
                    None,
                    MAX_TOOL_DOWNLOAD_BYTES,
                    &|got, total| on_progress(got, total, "正在下载模型…"),
                    is_cancelled,
                )?;
            }
            "archive-files" => {
                let pkg = PathBuf::from(&pkg_path);
                self.platform.http.download_to_file(
                    &def.download_url,
                    &pkg,
                    None,
                    MAX_TOOL_DOWNLOAD_BYTES,
                    &|got, total| on_progress(got, total, "正在下载压缩包…"),
                    is_cancelled,
                )?;
                if let Some(expected) = &def.package_sha256 {
                    verify_sha256(&pkg, expected)?;
                }
                on_progress(0, None, "正在解包 7z…");
                let entry_want = def.entry_path.as_deref().unwrap_or(&def.file_name);
                extract_7z_entry(&pkg, entry_want, Path::new(&part_path))?;
                let _ = std::fs::remove_file(&pkg);
            }
            _ => {
                // executable (.zip) / onnx-runtime (.nupkg zip)
                let pkg = PathBuf::from(&pkg_path);
                self.platform.http.download_to_file(
                    &def.download_url,
                    &pkg,
                    None,
                    MAX_TOOL_DOWNLOAD_BYTES,
                    &|got, total| on_progress(got, total, "正在下载压缩包…"),
                    is_cancelled,
                )?;
                if let Some(expected) = &def.package_sha256 {
                    verify_sha256(&pkg, expected)?;
                }
                on_progress(0, None, "正在解包…");
                let entry_want = def.entry_path.as_deref().unwrap_or(&def.file_name);
                extract_zip_entry(&pkg, entry_want, Path::new(&part_path))?;
                let target_dir = Path::new(&target_path)
                    .parent()
                    .map(Path::to_path_buf)
                    .unwrap_or_else(|| PathBuf::from(&cache_root));
                for comp in &def.companion_files {
                    let comp_dest = target_dir.join(&comp.file_name);
                    extract_zip_entry(&pkg, &comp.entry_path, &comp_dest)?;
                    verify_sha256(&comp_dest, &comp.file_sha256)?;
                }
                let _ = std::fs::remove_file(&pkg);
            }
        }

        if let Some(expected) = &def.file_sha256 {
            on_progress(0, None, "正在校验 SHA-256…");
            verify_sha256(Path::new(&part_path), expected)?;
        }

        let committed = self
            .backend
            .call::<ToolsInstallCommit>(
                &ToolsInstallCommitRequest {
                    tool: raw_tool,
                    part_path: part_path.clone(),
                    target_path: target_path.clone(),
                    companions: Vec::new(),
                },
                &CallControl::new(),
            )
            .map_err(|e| e.to_string())?;
        if committed.status != "ok" {
            return Err(committed
                .message
                .unwrap_or_else(|| "提交安装文件失败".to_string()));
        }
        Ok(committed.path.unwrap_or(target_path))
    }

    /// 检查 GitHub Releases 更新（匿名 Atom + tag 页 + expanded_assets，严格复用后端 `updates.*` 决策）。
    pub fn check_app_update(
        &self,
        current_version: &str,
        channel: &str,
        skipped_version: Option<&str>,
    ) -> UpdateCheckResult {
        let now = crate::format_convert::now_iso8601_utc8();
        if self.platform.paths.is_isolated()
            || std::env::var("MEDIA_TOOLS_DISABLE_UPDATES").as_deref() == Ok("1")
        {
            return UpdateCheckResult {
                state: UpdateCheckState::UpToDate,
                message: "隔离模式下已跳过在线检查。".to_string(),
                latest_version: None,
                release_tag: None,
                notes: String::new(),
                download_uri: None,
                checksums_uri: None,
                checked_at: now,
            };
        }

        let atom_resp = match self
            .platform
            .http
            .get_bytes(RELEASES_ATOM_URL, 2 * 1024 * 1024)
        {
            Ok(r) if (200..300).contains(&r.status) => r,
            Ok(r) => {
                return update_error(format!("拉取发布列表失败（HTTP {}）", r.status), now);
            }
            Err(e) => return update_error(format!("检查更新失败：{e}"), now),
        };
        let xml = String::from_utf8_lossy(&atom_resp.body).into_owned();
        let candidates = match self.backend.call::<UpdatesAtomCandidates>(
            &UpdatesAtomCandidatesRequest {
                xml,
                current_version: current_version.to_string(),
            },
            &CallControl::new(),
        ) {
            Ok(r) => r.candidates,
            Err(e) => return update_error(e.to_string(), now),
        };

        for cand in candidates {
            let tag_url = format!(
                "https://github.com/OuO1107/MediaTools/releases/tag/{}",
                cand.tag
            );
            let Ok(tag_resp) = self.platform.http.get_bytes(&tag_url, 4 * 1024 * 1024) else {
                continue;
            };
            if !(200..300).contains(&tag_resp.status) {
                continue;
            }
            let tag_html = String::from_utf8_lossy(&tag_resp.body).into_owned();
            let Ok(inspected) = self.backend.call::<UpdatesPageInspect>(
                &UpdatesPageInspectRequest {
                    html: tag_html,
                    channel: channel.to_string(),
                },
                &CallControl::new(),
            ) else {
                continue;
            };
            if !inspected.eligible {
                continue;
            }

            let assets_url = format!(
                "https://github.com/OuO1107/MediaTools/releases/expanded_assets/{}",
                cand.tag
            );
            let Ok(assets_resp) = self.platform.http.get_bytes(&assets_url, 1024 * 1024) else {
                continue;
            };
            if !(200..300).contains(&assets_resp.status) {
                continue;
            }
            let assets_html = String::from_utf8_lossy(&assets_resp.body).into_owned();
            let Ok(selected) = self.backend.call::<UpdatesAssetsSelect>(
                &UpdatesAssetsSelectRequest {
                    html: assets_html,
                    tag: cand.tag.clone(),
                    version: cand.version.clone(),
                },
                &CallControl::new(),
            ) else {
                continue;
            };

            let decide = self.backend.call::<UpdatesCheckDecide>(
                &UpdatesCheckDecideRequest {
                    current_version: current_version.to_string(),
                    skipped_version: skipped_version
                        .filter(|s| !s.trim().is_empty())
                        .map(ToString::to_string),
                    has_release: true,
                    release_version: Some(cand.version.clone()),
                },
                &CallControl::new(),
            );
            let (state, msg) = match decide {
                Ok(d) if d.state == "Available" => (UpdateCheckState::Available, d.message),
                Ok(d) => (UpdateCheckState::UpToDate, d.message),
                Err(e) => return update_error(e.to_string(), now),
            };
            return UpdateCheckResult {
                state,
                message: msg,
                latest_version: Some(cand.version),
                release_tag: Some(cand.tag),
                notes: cand.notes,
                download_uri: Some(selected.package.download_uri),
                checksums_uri: Some(selected.checksums.download_uri),
                checked_at: now,
            };
        }

        UpdateCheckResult {
            state: UpdateCheckState::UpToDate,
            message: format!("当前 v{current_version} 已是最新。"),
            latest_version: None,
            release_tag: None,
            notes: String::new(),
            download_uri: None,
            checksums_uri: None,
            checked_at: now,
        }
    }
}

fn update_error(message: String, checked_at: String) -> UpdateCheckResult {
    UpdateCheckResult {
        state: UpdateCheckState::Error,
        message,
        latest_version: None,
        release_tag: None,
        notes: String::new(),
        download_uri: None,
        checksums_uri: None,
        checked_at,
    }
}

fn verify_sha256(path: &Path, expected_hex: &str) -> Result<(), String> {
    let mut file = std::fs::File::open(path).map_err(|e| format!("打开校验文件失败：{e}"))?;
    verify_file_sha256(&mut file, expected_hex)
}

pub(crate) fn verify_file_sha256(
    file: &mut std::fs::File,
    expected_hex: &str,
) -> Result<(), String> {
    file.seek(SeekFrom::Start(0))
        .map_err(|e| format!("定位校验文件失败：{e}"))?;
    let mut hasher = Sha256::new();
    let mut buf = [0u8; 64 * 1024];
    loop {
        let n = file
            .read(&mut buf)
            .map_err(|e| format!("读取校验文件失败：{e}"))?;
        if n == 0 {
            break;
        }
        hasher.update(&buf[..n]);
    }
    let actual: String = hasher
        .finalize()
        .iter()
        .map(|b| format!("{b:02X}"))
        .collect();
    if !actual.eq_ignore_ascii_case(expected_hex.trim()) {
        return Err(format!(
            "SHA-256 校验不一致（期望 {}，实际 {}）",
            expected_hex.trim(),
            actual
        ));
    }
    Ok(())
}

fn extract_zip_entry(zip_path: &Path, entry_path: &str, dest: &Path) -> Result<(), String> {
    let file = std::fs::File::open(zip_path).map_err(|e| format!("打开 ZIP 失败：{e}"))?;
    let mut archive = zip::ZipArchive::new(file).map_err(|e| format!("解析 ZIP 失败：{e}"))?;
    let normalized = entry_path.replace('\\', "/");
    let mut found_idx = None;
    for i in 0..archive.len() {
        if let Ok(entry) = archive.by_index(i) {
            let name = entry.name().replace('\\', "/");
            if name.eq_ignore_ascii_case(&normalized)
                || name
                    .to_ascii_lowercase()
                    .ends_with(&format!("/{}", normalized.to_ascii_lowercase()))
            {
                found_idx = Some(i);
                break;
            }
        }
    }
    let idx = found_idx.ok_or_else(|| format!("ZIP 中未找到条目：{entry_path}"))?;
    let mut entry = archive
        .by_index(idx)
        .map_err(|e| format!("读取 ZIP 条目失败：{e}"))?;
    if let Some(parent) = dest.parent() {
        let _ = std::fs::create_dir_all(parent);
    }
    let mut out = std::fs::File::create(dest).map_err(|e| format!("创建解压目标失败：{e}"))?;
    std::io::copy(&mut entry, &mut out).map_err(|e| format!("解压 ZIP 条目失败：{e}"))?;
    Ok(())
}

fn extract_7z_entry(archive_path: &Path, entry_path: &str, dest: &Path) -> Result<(), String> {
    let target_norm = entry_path.replace('\\', "/").to_ascii_lowercase();
    let mut extracted = false;
    let mut reader =
        sevenz_rust2::ArchiveReader::open(archive_path, sevenz_rust2::Password::empty())
            .map_err(|e| format!("打开 7z 失败：{e}"))?;
    reader
        .for_each_entries(|entry, data| {
            let name = entry.name().replace('\\', "/").to_ascii_lowercase();
            if !entry.is_directory()
                && (name == target_norm || name.ends_with(&format!("/{target_norm}")))
            {
                if let Some(parent) = dest.parent() {
                    let _ = std::fs::create_dir_all(parent);
                }
                let mut out = std::fs::File::create(dest).map_err(|e| {
                    sevenz_rust2::Error::Io(e, std::borrow::Cow::Borrowed("create_dest"))
                })?;
                std::io::copy(data, &mut out).map_err(|e| {
                    sevenz_rust2::Error::Io(e, std::borrow::Cow::Borrowed("copy_entry"))
                })?;
                extracted = true;
                return Ok(false);
            }
            Ok(true)
        })
        .map_err(|e| format!("解包 7z 失败：{e}"))?;

    if !extracted {
        return Err(format!("7z 压缩包中未找到条目：{entry_path}"));
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use mt_backend::FakeBackend;

    #[test]
    fn external_tools_catalog_loads_all_six_entries() {
        let tmp = std::env::temp_dir().join(format!("mt-tools-test-{}", uuid::Uuid::new_v4()));
        let svc = ToolsService::new(Arc::new(FakeBackend::new()), PlatformBundle::fake(tmp));
        let ids: Vec<&str> = svc.definitions().iter().map(|d| d.id.as_str()).collect();
        assert_eq!(
            ids,
            vec![
                "ffmpeg",
                "ffprobe",
                "orientation-model",
                "mpv",
                "onnx-runtime",
                "parse-video"
            ]
        );
    }

    #[test]
    fn verify_file_sha256_starts_from_file_beginning() {
        let tmp = std::env::temp_dir().join(format!("mt-tools-hash-{}", uuid::Uuid::new_v4()));
        std::fs::create_dir_all(&tmp).expect("创建测试目录");
        let path = tmp.join("sample.bin");
        let data = b"full file hash regression payload";
        std::fs::write(&path, data).expect("写入测试文件");
        let expected: String = Sha256::digest(data)
            .iter()
            .map(|b| format!("{b:02X}"))
            .collect();
        let mut file = std::fs::File::open(&path).expect("打开测试文件");
        file.seek(SeekFrom::Start(10)).expect("移动到文件中部");
        verify_file_sha256(&mut file, &expected).expect("应从头校验完整文件");
        file.seek(SeekFrom::End(0)).expect("移动到文件末尾");
        verify_file_sha256(&mut file, &expected).expect("游标在末尾也应从头校验");
        assert!(verify_file_sha256(&mut file, "00").is_err());
        let _ = std::fs::remove_dir_all(&tmp);
    }
}
