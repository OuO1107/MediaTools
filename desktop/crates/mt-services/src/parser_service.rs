use mt_backend::{Backend, BackendExt as _, CallControl, CancelToken};
use mt_contract::parser::{
    ParserApiEnvelope, ParserApiEnvelopeRequest, ParserCliExtractJson, ParserCliExtractJsonRequest,
    ParserCliFormatError, ParserCliFormatErrorRequest, ParserCredentialsRequest,
    ParserDownloadBaseName, ParserDownloadBaseNameRequest, ParserDownloadFinalExtRequest,
    ParserDownloadFinalExtension, ParserDownloadProxyUri, ParserDownloadProxyUriRequest,
    ParserDownloadReferer, ParserDownloadRefererRequest, ParserDownloadSanitizeFilename,
    ParserJsonRequest, ParserLinksExtract, ParserMediaItem, ParserModelsCredentialsError,
    ParserParseResponse, ParserResponseParse, ParserSourceIsWechatUrl, ParserSourceNormalize,
    ParserSourceRequest, ParserStringValueRequest, ParserTextRequest, ParserThumbCacheKey,
    ParserThumbCacheKeyRequest, ParserThumbInspect, ParserUrlRequest, ParserVideoJsonParse,
};
use mt_platform::PlatformBundle;
use serde::{Deserialize, Serialize};
use serde_json::json;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::sync::Arc;
use std::time::{SystemTime, UNIX_EPOCH};

const PARSER_AUTH_ENTROPY: &[u8] = b"MediaTools.AssetParser.Auth.v1";
const FLYPARSE_API_BASE: &str = "https://parse.flyinglife.cn/api";

/// 飞解析加密存储凭据（与 WinUI `auth.dpapi` 双向兼容，不区分大小写反序列化）。
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct ParserAuthCredentials {
    #[serde(default, alias = "email")]
    pub email: String,
    #[serde(default, alias = "password")]
    pub password: String,
    #[serde(default, alias = "sessionId")]
    pub session_id: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct ParserAppOptions {
    #[serde(default)]
    pub download_directory: String,
    #[serde(default = "default_manual_mode")]
    pub download_mode: String, // "manual" | "automatic"
    #[serde(default = "default_parse_source")]
    pub parse_source: String, // "parse-video" | "flyparse"
    #[serde(default)]
    pub open_folder_after_download: bool,
    #[serde(default = "default_true")]
    pub auto_download_audio: bool,
    #[serde(default = "default_true")]
    pub auto_download_video: bool,
    #[serde(default = "default_true")]
    pub auto_download_image: bool,
    #[serde(default)]
    pub auto_download_text: bool,
}

fn default_manual_mode() -> String {
    "manual".to_string()
}
fn default_parse_source() -> String {
    "parse-video".to_string()
}
fn default_true() -> bool {
    true
}

impl Default for ParserAppOptions {
    fn default() -> Self {
        Self {
            download_directory: String::new(),
            download_mode: default_manual_mode(),
            parse_source: default_parse_source(),
            open_folder_after_download: false,
            auto_download_audio: true,
            auto_download_video: true,
            auto_download_image: true,
            auto_download_text: false,
        }
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct ParserHistoryEntry {
    #[serde(default)]
    pub id: String,
    #[serde(default)]
    pub created_at: String,
    #[serde(default)]
    pub link: String,
    #[serde(default)]
    pub source: String,
    #[serde(default)]
    pub title: String,
    #[serde(default)]
    pub text: String,
    #[serde(default)]
    pub additional_info: String,
    #[serde(default)]
    pub summary: String,
    #[serde(default)]
    pub status: String,
    #[serde(default)]
    pub thumbnail_cache_file: String,
    #[serde(default)]
    pub used_image_fallback: bool,
    #[serde(default)]
    pub items: Vec<ParserMediaItem>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct ParserLocalStoreData {
    #[serde(default)]
    pub options: ParserAppOptions,
    #[serde(default)]
    pub history: Vec<ParserHistoryEntry>,
}

pub struct AssetParserService {
    backend: Arc<dyn Backend>,
    platform: PlatformBundle,
}

impl AssetParserService {
    pub fn new(backend: Arc<dyn Backend>, platform: PlatformBundle) -> Self {
        Self { backend, platform }
    }

    pub fn load_local_store(&self) -> ParserLocalStoreData {
        for cand in self.platform.paths.parser_history_candidates() {
            if let Ok(raw) = std::fs::read_to_string(&cand)
                && let Ok(mut parsed) = serde_json::from_str::<ParserLocalStoreData>(&raw)
            {
                if parsed.options.download_directory.trim().is_empty() {
                    parsed.options.download_directory = self
                        .platform
                        .paths
                        .downloads_dir()
                        .to_string_lossy()
                        .into_owned();
                }
                return parsed;
            }
        }
        let mut data = ParserLocalStoreData::default();
        data.options.download_directory = self
            .platform
            .paths
            .downloads_dir()
            .to_string_lossy()
            .into_owned();
        data
    }

    pub fn save_local_store(&self, data: &ParserLocalStoreData) -> Result<(), String> {
        let json = serde_json::to_string_pretty(data).map_err(|e| e.to_string())?;
        let mut last_err = "无可用写入路径".to_string();
        for cand in self.platform.paths.parser_history_candidates() {
            if let Some(parent) = cand.parent()
                && std::fs::create_dir_all(parent).is_err()
            {
                continue;
            }
            let tmp = cand.with_extension("json.tmp");
            if std::fs::write(&tmp, json.as_bytes()).is_ok() {
                if cand.exists() {
                    let _ = std::fs::remove_file(&cand);
                }
                if std::fs::rename(&tmp, &cand).is_ok() {
                    return Ok(());
                }
                let _ = std::fs::remove_file(&tmp);
            }
            last_err = format!("写入 {} 失败", cand.display());
        }
        Err(last_err)
    }

    pub fn load_credentials(&self) -> Option<ParserAuthCredentials> {
        for cand in self.platform.paths.parser_auth_candidates() {
            if let Ok(cipher) = std::fs::read(&cand)
                && cipher.len() <= 64 * 1024
                && let Ok(plain) = self.platform.dpapi.unprotect(&cipher, PARSER_AUTH_ENTROPY)
                && let Ok(creds) = serde_json::from_slice::<ParserAuthCredentials>(&plain)
            {
                return Some(creds);
            }
        }
        None
    }

    pub fn save_credentials(&self, creds: &ParserAuthCredentials) -> Result<(), String> {
        if let Ok(resp) = self.backend.call::<ParserModelsCredentialsError>(
            &ParserCredentialsRequest {
                email: creds.email.clone(),
                password: creds.password.clone(),
            },
            &CallControl::new(),
        ) && let Some(err) = resp.error
            && !err.is_empty()
        {
            return Err(err);
        }
        let plain = serde_json::to_vec(creds).map_err(|e| e.to_string())?;
        let cipher = self.platform.dpapi.protect(&plain, PARSER_AUTH_ENTROPY)?;
        let mut last_err = "无法保存凭据".to_string();
        for cand in self.platform.paths.parser_auth_candidates() {
            if let Some(parent) = cand.parent()
                && std::fs::create_dir_all(parent).is_err()
            {
                continue;
            }
            let tmp = cand.with_extension("dpapi.tmp");
            if std::fs::write(&tmp, &cipher).is_ok() {
                if cand.exists() {
                    let _ = std::fs::remove_file(&cand);
                }
                if std::fs::rename(&tmp, &cand).is_ok() {
                    return Ok(());
                }
                let _ = std::fs::remove_file(&tmp);
            }
            last_err = format!("写入 {} 失败", cand.display());
        }
        Err(last_err)
    }

    pub fn extract_links(&self, text: &str) -> Vec<String> {
        self.backend
            .call::<ParserLinksExtract>(
                &ParserTextRequest {
                    text: text.to_string(),
                },
                &CallControl::new(),
            )
            .map(|r| r.links)
            .unwrap_or_else(|_| {
                text.split_whitespace()
                    .filter(|s| s.starts_with("http://") || s.starts_with("https://"))
                    .map(ToString::to_string)
                    .collect()
            })
    }

    pub fn normalize_source(&self, source: &str) -> String {
        self.backend
            .call::<ParserSourceNormalize>(
                &ParserSourceRequest {
                    source: source.to_string(),
                },
                &CallControl::new(),
            )
            .map(|r| r.value)
            .unwrap_or_else(|_| {
                if source.eq_ignore_ascii_case("flyparse") {
                    "flyparse".to_string()
                } else {
                    "parse-video".to_string()
                }
            })
    }

    pub fn is_wechat_url(&self, url: &str) -> bool {
        self.backend
            .call::<ParserSourceIsWechatUrl>(
                &ParserUrlRequest {
                    url: url.to_string(),
                },
                &CallControl::new(),
            )
            .map(|r| r.value)
            .unwrap_or_else(|_| url.to_ascii_lowercase().contains("weixin.qq.com"))
    }

    /// 飞解析登录并持久化 `session_id` 到 DPAPI。
    pub fn flyparse_login(&self, email: &str, password: &str) -> Result<String, String> {
        let body = json!({ "email": email.trim(), "password": password }).to_string();
        let resp = self.platform.http.post_json(
            &format!("{FLYPARSE_API_BASE}/login.php"),
            &body,
            &[],
            1024 * 1024,
        )?;
        let raw_text = String::from_utf8_lossy(&resp.body).into_owned();
        let env = self
            .backend
            .call::<ParserApiEnvelope>(
                &ParserApiEnvelopeRequest {
                    status: resp.status as i32,
                    http_success: (200..300).contains(&resp.status),
                    body: raw_text,
                },
                &CallControl::new(),
            )
            .map_err(|e| format!("解析登录响应失败：{e}"))?;
        if !env.success {
            return Err(if env.message.is_empty() {
                "飞解析登录失败".to_string()
            } else {
                env.message
            });
        }
        let data_str = env
            .data_json
            .ok_or_else(|| "飞解析登录响应缺少 data".to_string())?;
        let data_val: serde_json::Value =
            serde_json::from_str(&data_str).map_err(|e| format!("解析登录数据失败：{e}"))?;
        let sid = data_val
            .get("session_id")
            .and_then(|v| v.as_str())
            .unwrap_or_default()
            .to_string();
        if sid.is_empty() {
            return Err("登录成功但未返回 session_id".to_string());
        }
        self.save_credentials(&ParserAuthCredentials {
            email: email.trim().to_string(),
            password: password.to_string(),
            session_id: sid.clone(),
        })?;
        Ok(sid)
    }

    /// 严格按选定解析源解析单条链接（绝不自动切换解析源）。
    pub fn parse_link(
        &self,
        url: &str,
        source: &str,
        parse_video_exe: &str,
    ) -> Result<ParserParseResponse, String> {
        let src = self.normalize_source(source);
        if src == "parse-video" {
            if self.is_wechat_url(url) {
                return Err("视频号链接不支持 parse-video，请手动切换到「飞解析」源。".to_string());
            }
            return self.parse_via_cli(parse_video_exe, url);
        }
        self.parse_via_flyparse(url)
    }

    fn parse_via_cli(&self, exe: &str, url: &str) -> Result<ParserParseResponse, String> {
        if exe.trim().is_empty() || !Path::new(exe).is_file() {
            return Err(
                "未找到 parse-video 工具，请先在「设置 → 外部工具」中下载或定位。".to_string(),
            );
        }
        let mut cmd = Command::new(exe);
        cmd.args(["parse", "--format", "json", url])
            .stdin(Stdio::null())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped());
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            cmd.creation_flags(0x0800_0000);
        }
        let output = cmd
            .output()
            .map_err(|e| format!("启动 parse-video 失败：{e}"))?;
        let stdout = String::from_utf8_lossy(&output.stdout).into_owned();
        let stderr = String::from_utf8_lossy(&output.stderr).into_owned();
        let code = output.status.code().unwrap_or(-1);
        if !output.status.success() {
            let err_msg = self
                .backend
                .call::<ParserCliFormatError>(
                    &ParserCliFormatErrorRequest {
                        stderr: stderr.clone(),
                        stdout: stdout.clone(),
                        exit_code: code,
                    },
                    &CallControl::new(),
                )
                .map(|r| r.value)
                .unwrap_or_else(|_| format!("parse-video 退出码 {code}: {stderr}"));
            return Err(err_msg);
        }
        let json_str = self
            .backend
            .call::<ParserCliExtractJson>(
                &ParserCliExtractJsonRequest { stdout },
                &CallControl::new(),
            )
            .map(|r| r.value)
            .map_err(|e| format!("提取 CLI JSON 失败：{e}"))?;
        let parsed = self
            .backend
            .call::<ParserVideoJsonParse>(
                &ParserJsonRequest { json: json_str },
                &CallControl::new(),
            )
            .map_err(|e| format!("解析 parse-video 输出失败：{e}"))?;
        if !parsed.ok {
            return Err(if parsed.error_message.is_empty() {
                "链接解析未返回有效媒体".to_string()
            } else {
                parsed.error_message
            });
        }
        parsed.result.ok_or_else(|| "链接解析结果为空".to_string())
    }

    fn parse_via_flyparse(&self, url: &str) -> Result<ParserParseResponse, String> {
        let mut creds = self
            .load_credentials()
            .filter(|c| !c.email.trim().is_empty() && !c.password.is_empty())
            .ok_or_else(|| "请先在「账号管理」登录飞解析账号。".to_string())?;

        if creds.session_id.is_empty() {
            creds.session_id = self.flyparse_login(&creds.email, &creds.password)?;
        }

        let try_once = |sid: &str,
                        image_mode: bool|
         -> Result<(bool, Result<ParserParseResponse, String>), String> {
            let body = if image_mode {
                json!({ "url": url, "type": "image", "mode": "image" }).to_string()
            } else {
                json!({ "url": url }).to_string()
            };
            let resp = self.platform.http.post_json(
                &format!("{FLYPARSE_API_BASE}/parse.php"),
                &body,
                &[("X-Session-Id", sid)],
                4 * 1024 * 1024,
            )?;
            let text = String::from_utf8_lossy(&resp.body).into_owned();
            let env = self
                .backend
                .call::<ParserApiEnvelope>(
                    &ParserApiEnvelopeRequest {
                        status: resp.status as i32,
                        http_success: (200..300).contains(&resp.status),
                        body: text,
                    },
                    &CallControl::new(),
                )
                .map_err(|e| e.to_string())?;
            if env.invalid_session {
                return Ok((true, Err("登录态已过期".to_string())));
            }
            if !env.success {
                return Ok((
                    false,
                    Err(if env.message.is_empty() {
                        "飞解析接口返回失败".to_string()
                    } else {
                        env.message
                    }),
                ));
            }
            let data_json = env.data_json.unwrap_or_else(|| "{}".to_string());
            let mut parsed = self
                .backend
                .call::<ParserResponseParse>(
                    &ParserJsonRequest { json: data_json },
                    &CallControl::new(),
                )
                .map_err(|e| e.to_string())?;
            if image_mode {
                parsed.used_image_fallback = true;
            }
            Ok((false, Ok(parsed)))
        };

        let (invalid, first_res) = try_once(&creds.session_id, false)?;
        let res = if invalid {
            creds.session_id = self.flyparse_login(&creds.email, &creds.password)?;
            try_once(&creds.session_id, false)?.1
        } else {
            first_res
        };
        match res {
            Ok(parsed) => Ok(parsed),
            Err(primary_err) => {
                // 非鉴权错误自动尝试一次图片模式兜底
                match try_once(&creds.session_id, true) {
                    Ok((_, Ok(fallback))) if !fallback.media_items.is_empty() => Ok(fallback),
                    _ => Err(primary_err),
                }
            }
        }
    }

    /// 缓存并读取封面缩略图字节（自动校验图片真实头与扩展名）。
    pub fn fetch_thumbnail_cached(
        &self,
        thumb_url: &str,
        original_link: &str,
    ) -> Option<(String, Vec<u8>)> {
        if thumb_url.trim().is_empty() {
            return None;
        }
        let cache_dir = self.platform.paths.parser_thumbnails_dir();
        let key = self
            .backend
            .call::<ParserThumbCacheKey>(
                &ParserThumbCacheKeyRequest {
                    url: thumb_url.to_string(),
                    content_type: String::new(),
                },
                &CallControl::new(),
            )
            .ok()?;
        let fname = format!("{}{}", key.hash, key.extension);
        let target = cache_dir.join(&fname);
        if target.is_file()
            && let Ok(bytes) = std::fs::read(&target)
        {
            return Some((fname, bytes));
        }

        let referer = self
            .backend
            .call::<ParserDownloadReferer>(
                &ParserDownloadRefererRequest {
                    url: thumb_url.to_string(),
                    original_link: original_link.to_string(),
                },
                &CallControl::new(),
            )
            .ok()
            .and_then(|r| r.value);
        let headers: Vec<(&str, &str)> = referer
            .as_deref()
            .map(|r| vec![("Referer", r)])
            .unwrap_or_default();
        let resp = self
            .platform
            .http
            .get_bytes_with_headers(thumb_url, &headers, 10 * 1024 * 1024)
            .ok()?;
        if !(200..300).contains(&resp.status) {
            return None;
        }
        let inspect = self
            .backend
            .call_binary::<ParserThumbInspect>(&json!({}), &resp.body, &CallControl::new())
            .ok()?;
        if !inspect.valid {
            return None;
        }
        let real_fname = format!("{}{}", key.hash, inspect.extension);
        let real_path = cache_dir.join(&real_fname);
        let _ = std::fs::create_dir_all(&cache_dir);
        let tmp = real_path.with_extension("tmp");
        if std::fs::write(&tmp, &resp.body).is_ok() {
            let _ = std::fs::rename(&tmp, &real_path);
        }
        Some((real_fname, resp.body))
    }

    /// 下载单个媒体项（直链 + Referer，非 parse-video 源失败自动切飞解析代理，原子发布）。
    #[allow(clippy::too_many_arguments)]
    pub fn download_media_item(
        &self,
        entry_title: &str,
        original_link: &str,
        source: &str,
        item: &ParserMediaItem,
        dest_dir: &Path,
        cancel: CancelToken,
        on_progress: &(dyn Fn(u64, Option<u64>) + Send + Sync),
    ) -> Result<String, String> {
        let base_name = self
            .backend
            .call::<ParserDownloadBaseName>(
                &ParserDownloadBaseNameRequest {
                    title: entry_title.to_string(),
                    item_name: item.name.clone(),
                },
                &CallControl::new(),
            )
            .map(|r| r.value)
            .unwrap_or_else(|_| "media".to_string());
        let safe_base = self
            .backend
            .call::<ParserDownloadSanitizeFilename>(
                &ParserStringValueRequest { value: base_name },
                &CallControl::new(),
            )
            .map(|r| r.value)
            .unwrap_or_else(|_| "media".to_string());
        let ext = self
            .backend
            .call::<ParserDownloadFinalExtension>(
                &ParserDownloadFinalExtRequest {
                    format: item.format.clone(),
                    url: item.url.clone(),
                    disposition_name: String::new(),
                    content_type: String::new(),
                },
                &CallControl::new(),
            )
            .map(|r| r.value)
            .unwrap_or_else(|_| ".mp4".to_string());

        std::fs::create_dir_all(dest_dir).map_err(|e| format!("创建下载目录失败：{e}"))?;
        let final_path = unique_download_path(dest_dir, &safe_base, &ext);
        let part_dir = self.platform.paths.parser_partials_dir();
        let _ = std::fs::create_dir_all(&part_dir);
        let part_path = part_dir.join(format!("{}.part", uuid::Uuid::new_v4().simple()));

        let referer = self
            .backend
            .call::<ParserDownloadReferer>(
                &ParserDownloadRefererRequest {
                    url: item.url.clone(),
                    original_link: original_link.to_string(),
                },
                &CallControl::new(),
            )
            .ok()
            .and_then(|r| r.value);
        let headers: Vec<(&str, &str)> = referer
            .as_deref()
            .map(|r| vec![("Referer", r)])
            .unwrap_or_default();
        let is_cancelled = || cancel.status() != 0;

        let direct = self.platform.http.download_to_file_with_headers(
            &item.url,
            &part_path,
            &headers,
            None,
            2 * 1024 * 1024 * 1024,
            on_progress,
            &is_cancelled,
        );
        if let Err(direct_err) = direct {
            if is_cancelled() {
                let _ = std::fs::remove_file(&part_path);
                return Err("已取消下载".to_string());
            }
            if source != "parse-video"
                && let Ok(proxy) = self.backend.call::<ParserDownloadProxyUri>(
                    &ParserDownloadProxyUriRequest {
                        url: item.url.clone(),
                        original_link: original_link.to_string(),
                        title: entry_title.to_string(),
                        item_name: item.name.clone(),
                        item_type: item.media_type.clone(),
                    },
                    &CallControl::new(),
                )
            {
                self.platform
                    .http
                    .download_to_file_with_headers(
                        &proxy.value,
                        &part_path,
                        &[],
                        None,
                        2 * 1024 * 1024 * 1024,
                        on_progress,
                        &is_cancelled,
                    )
                    .inspect_err(|_| {
                        let _ = std::fs::remove_file(&part_path);
                    })?;
            } else {
                let _ = std::fs::remove_file(&part_path);
                return Err(direct_err);
            }
        }

        // 原子发布到最终目录
        let staged_final = final_path.with_extension(format!(
            "{}.{}.part",
            ext.trim_start_matches('.'),
            uuid::Uuid::new_v4().simple()
        ));
        std::fs::copy(&part_path, &staged_final).map_err(|e| {
            let _ = std::fs::remove_file(&part_path);
            format!("发布下载文件失败：{e}")
        })?;
        std::fs::rename(&staged_final, &final_path).map_err(|e| {
            let _ = std::fs::remove_file(&staged_final);
            let _ = std::fs::remove_file(&part_path);
            format!("重命名下载成品失败：{e}")
        })?;
        let _ = std::fs::remove_file(&part_path);
        Ok(final_path.to_string_lossy().into_owned())
    }

    pub fn now_iso_compact() -> String {
        let secs = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_secs())
            .unwrap_or(0);
        format!("{secs}")
    }
}

fn unique_download_path(dir: &Path, stem: &str, ext: &str) -> PathBuf {
    let first = dir.join(format!("{stem}{ext}"));
    if !first.exists() {
        return first;
    }
    for n in 2..10_000usize {
        let cand = dir.join(format!("{stem} ({n}){ext}"));
        if !cand.exists() {
            return cand;
        }
    }
    first
}
