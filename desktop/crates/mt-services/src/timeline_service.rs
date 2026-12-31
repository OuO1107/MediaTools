//! 时间线转换服务与剪映草稿解密小进程客户端（D3：原样保留 `MediaTools.DecryptWorker.exe`，
//! 重写主程序侧 `JYDR` 二进制命名管道客户端）。

use mt_backend::{Backend, BackendExt as _, CallControl, CancelToken};
use mt_contract::timeline::{
    CommonWaveformRead, CommonWaveformReadRequest, DiscoveredDraft, DiscoveredProject,
    ParsedTimeline, ResolveConversionOptions, ResolveConversionRun, ResolveConversionRunRequest,
    ResolveConversionRunResponse, ResolveDiscoveryScan, ResolveDiscoveryScanRequest,
    ResolveTimelineParse, ResolveTimelineParseRequest,
};
use mt_platform::{NamedPipeServer, PlatformBundle};
use std::collections::HashMap;
use std::io::Read;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::sync::{Arc, Mutex};
use std::time::Duration;

const JYDR_MAGIC: i32 = 0x5244_594A; // b"JYDR" LE
const CMD_DECRYPT: i32 = 1;
const CMD_QUIT: i32 = 2;
const MAX_PLAIN_CACHE: usize = 32;

#[derive(Debug, Clone)]
pub struct DraftSummaryItem {
    pub draft: DiscoveredDraft,
    pub project_name: String,
    pub cover_path: Option<String>,
    pub timeline: Option<ParsedTimeline>,
    pub decrypted: bool,
    pub error: String,
}

struct RunningDecryptWorker {
    child: Child,
    pipe: NamedPipeServer,
    requests: usize,
}

impl RunningDecryptWorker {
    fn shutdown(mut self) {
        let mut quit_frame = [0u8; 8];
        quit_frame[0..4].copy_from_slice(&JYDR_MAGIC.to_le_bytes());
        quit_frame[4..8].copy_from_slice(&CMD_QUIT.to_le_bytes());
        let _ = self
            .pipe
            .write_all(&quit_frame, Duration::from_millis(500), &|| false);
        drop(self.pipe);
        let deadline = std::time::Instant::now() + Duration::from_millis(1200);
        while std::time::Instant::now() < deadline {
            if let Ok(Some(_)) = self.child.try_wait() {
                return;
            }
            std::thread::sleep(Duration::from_millis(30));
        }
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

pub struct TimelineService {
    backend: Arc<dyn Backend>,
    platform: PlatformBundle,
    worker: Mutex<Option<RunningDecryptWorker>>,
    plain_cache: Mutex<HashMap<String, (u64, String)>>,
    preferred_component: Mutex<Option<PathBuf>>,
}

impl TimelineService {
    pub fn new(backend: Arc<dyn Backend>, platform: PlatformBundle) -> Self {
        Self {
            backend,
            platform,
            worker: Mutex::new(None),
            plain_cache: Mutex::new(HashMap::new()),
            preferred_component: Mutex::new(None),
        }
    }

    pub fn default_roots(&self, configured_root: &str) -> Vec<String> {
        let mut roots = Vec::new();
        for part in configured_root.split('|') {
            let trimmed = part.trim();
            if !trimmed.is_empty() && Path::new(trimmed).exists() {
                roots.push(trimmed.to_string());
            }
        }
        if let Some(def) = self.platform.paths.default_jianying_draft_root()
            && def.exists()
        {
            let s = def.to_string_lossy().into_owned();
            if !roots.iter().any(|r| r.eq_ignore_ascii_case(&s)) {
                roots.push(s);
            }
        }
        roots
    }

    pub fn discover_projects(&self, roots: &[String], refresh: bool) -> Vec<DiscoveredProject> {
        let mut all = Vec::new();
        for root in roots {
            if let Ok(resp) = self.backend.call::<ResolveDiscoveryScan>(
                &ResolveDiscoveryScanRequest {
                    root: root.clone(),
                    refresh,
                },
                &CallControl::new(),
            ) {
                all.extend(resp.projects);
            }
        }
        all.sort_by_key(|a| std::cmp::Reverse(a.modified_ticks));
        all
    }

    /// 扫描并按需解析草稿（加密草稿在非测试隔离下自动经 `MediaTools.DecryptWorker.exe` 解密）。
    pub fn load_and_parse_draft(
        &self,
        json_path: &str,
        cancel: &CancelToken,
    ) -> Result<(ParsedTimeline, bool), String> {
        let (plain_json, decrypted) = self.read_or_decrypt_draft_json(json_path, cancel)?;
        let resp = self
            .backend
            .call::<ResolveTimelineParse>(
                &ResolveTimelineParseRequest {
                    root_json: plain_json,
                    path: Some(json_path.to_string()),
                },
                &CallControl::with_cancel(cancel.clone()),
            )
            .map_err(|e| format!("解析时间线草稿失败：{e}"))?;
        Ok((resp.timeline, decrypted))
    }

    pub fn read_waveform(
        &self,
        ffmpeg_path: &str,
        source: &str,
        start_secs: f64,
        duration_secs: f64,
        cancel: CancelToken,
    ) -> Vec<f64> {
        if ffmpeg_path.trim().is_empty() || source.trim().is_empty() || duration_secs <= 0.05 {
            return Vec::new();
        }
        self.backend
            .call::<CommonWaveformRead>(
                &CommonWaveformReadRequest {
                    ffmpeg: ffmpeg_path.to_string(),
                    source: source.to_string(),
                    start: format!("{start_secs:.3}"),
                    duration: format!("{duration_secs:.3}"),
                    samples: 256,
                },
                &CallControl::with_cancel(cancel),
            )
            .map(|r| r.peaks)
            .unwrap_or_default()
    }

    /// 执行剪映草稿转达芬奇 XML（若草稿为密文，先解密落暂存明文 JSON 再交给 `resolve.conversion.run`）。
    #[allow(clippy::too_many_arguments)]
    pub fn run_conversion(
        &self,
        draft_json_path: &str,
        output_directory: &str,
        output_types: &str,
        ffprobe_path: &str,
        options: Option<ResolveConversionOptions>,
        cancel: CancelToken,
        on_progress: &(dyn Fn(i32, String) + Send + Sync),
    ) -> Result<ResolveConversionRunResponse, String> {
        let (plain_json, was_decrypted) =
            self.read_or_decrypt_draft_json(draft_json_path, &cancel)?;
        let mut temp_plain: Option<PathBuf> = None;
        let effective_input = if was_decrypted {
            let tmp = std::env::temp_dir().join(format!(
                "mt-resolve-decrypted-{}.json",
                uuid::Uuid::new_v4().simple()
            ));
            std::fs::write(&tmp, plain_json.as_bytes())
                .map_err(|e| format!("写入解密暂存草稿失败：{e}"))?;
            let s = tmp.to_string_lossy().into_owned();
            temp_plain = Some(tmp);
            s
        } else {
            draft_json_path.to_string()
        };

        let prog_cb = |val: serde_json::Value| {
            let msg = val
                .get("message")
                .and_then(|v| v.as_str())
                .unwrap_or_default()
                .to_string();
            let pct = val.get("percent").and_then(|v| v.as_i64()).unwrap_or(-1) as i32;
            on_progress(pct, msg);
        };
        let ctl = CallControl::with_progress(cancel, &prog_cb);
        let res = self.backend.call::<ResolveConversionRun>(
            &ResolveConversionRunRequest {
                input_path: effective_input,
                output_directory: output_directory.to_string(),
                output_types: output_types.to_string(),
                ffprobe_path: ffprobe_path.to_string(),
                options,
            },
            &ctl,
        );
        if let Some(tmp) = temp_plain {
            let _ = std::fs::remove_file(tmp);
        }
        res.map_err(|e| format!("转换时间线 XML 失败：{e}"))
    }

    pub fn shutdown_decrypt_worker(&self) {
        if let Ok(mut g) = self.worker.lock()
            && let Some(w) = g.take()
        {
            w.shutdown();
        }
        if let Ok(mut c) = self.plain_cache.lock() {
            c.clear();
        }
    }

    pub fn read_or_decrypt_draft_json(
        &self,
        json_path: &str,
        cancel: &CancelToken,
    ) -> Result<(String, bool), String> {
        let meta = std::fs::metadata(json_path).map_err(|e| format!("无法读取草稿：{e}"))?;
        if meta.len() > 64 * 1024 * 1024 {
            return Err("草稿文件超过 64 MiB 预览上限".to_string());
        }
        let raw = std::fs::read(json_path).map_err(|e| format!("读取草稿字节失败：{e}"))?;
        if looks_like_json(&raw) {
            let text = String::from_utf8(raw).map_err(|e| format!("草稿 UTF-8 解码失败：{e}"))?;
            return Ok((text, false));
        }

        if self.platform.paths.is_isolated() {
            return Err("草稿已加密（隔离测试环境不启动解密小进程）".to_string());
        }

        let cache_key = json_path.to_ascii_lowercase();
        if let Ok(g) = self.plain_cache.lock()
            && let Some((len, text)) = g.get(&cache_key)
            && *len == meta.len()
        {
            return Ok((text.clone(), true));
        }

        let plain = self.decrypt_via_worker(&raw, cancel)?;
        if let Ok(mut g) = self.plain_cache.lock() {
            if g.len() >= MAX_PLAIN_CACHE {
                g.clear();
            }
            g.insert(cache_key, (meta.len(), plain.clone()));
        }
        Ok((plain, true))
    }

    fn locate_decrypt_worker(&self) -> Option<PathBuf> {
        let base = &self.platform.paths.base_directory;
        let cands = [
            base.join("MediaTools.DecryptWorker.exe"),
            base.join("decrypt-worker")
                .join("MediaTools.DecryptWorker.exe"),
        ];
        cands.into_iter().find(|p| p.is_file())
    }

    fn decrypt_via_worker(&self, encrypted: &[u8], cancel: &CancelToken) -> Result<String, String> {
        let Some(worker_exe) = self.locate_decrypt_worker() else {
            return Err("草稿已加密，但未找到 MediaTools.DecryptWorker.exe".to_string());
        };
        let components = self.discover_jianying_components();
        if components.is_empty() {
            return Err("草稿已加密，且本机未找到剪映组件目录（videoeditor.dll）".to_string());
        }

        let mut last_err = "剪映解密失败".to_string();
        for comp_dir in components {
            if cancel.status() != 0 {
                return Err("已取消解密".to_string());
            }
            match self.call_decrypt_worker(&worker_exe, &comp_dir, encrypted, cancel) {
                Ok(plain) => {
                    if let Ok(mut pref) = self.preferred_component.lock() {
                        *pref = Some(comp_dir);
                    }
                    return Ok(plain);
                }
                Err(e) => last_err = e,
            }
        }
        Err(last_err)
    }

    fn call_decrypt_worker(
        &self,
        worker_exe: &Path,
        comp_dir: &Path,
        encrypted: &[u8],
        cancel: &CancelToken,
    ) -> Result<String, String> {
        let mut guard = self
            .worker
            .lock()
            .map_err(|_| "解密小进程会话锁异常".to_string())?;

        // 超过 200 次请求自动轮换释放 C++ 堆内存
        if guard.as_ref().is_some_and(|w| w.requests >= 200)
            && let Some(old) = guard.take()
        {
            old.shutdown();
        }

        if guard.is_none() {
            let pipe_name = format!("MediaTools.DecryptWorker.{}", uuid::Uuid::new_v4().simple());
            let mut pipe = NamedPipeServer::create(&pipe_name)?;
            let mut cmd = Command::new(worker_exe);
            cmd.arg("--pipe")
                .arg(&pipe_name)
                .arg("--parent-pid")
                .arg(std::process::id().to_string())
                .stdin(Stdio::null())
                .stdout(Stdio::piped())
                .stderr(Stdio::piped());
            if let Some(dir) = worker_exe.parent() {
                cmd.current_dir(dir);
            }
            #[cfg(windows)]
            {
                use std::os::windows::process::CommandExt;
                cmd.creation_flags(0x0800_0000); // CREATE_NO_WINDOW
            }
            let mut child = cmd
                .spawn()
                .map_err(|e| format!("启动 MediaTools.DecryptWorker.exe 失败：{e}"))?;

            // 必须持续排空 stdout/stderr，防止 videoeditor.dll 写满 4KB 管道缓冲区死锁
            if let Some(mut out) = child.stdout.take() {
                std::thread::spawn(move || {
                    let mut buf = [0u8; 4096];
                    while matches!(out.read(&mut buf), Ok(n) if n > 0) {}
                });
            }
            if let Some(mut err) = child.stderr.take() {
                std::thread::spawn(move || {
                    let mut buf = [0u8; 4096];
                    while matches!(err.read(&mut buf), Ok(n) if n > 0) {}
                });
            }

            let is_cancelled = || cancel.status() != 0;
            if let Err(e) = pipe.wait_connect(Duration::from_secs(15), &is_cancelled) {
                let _ = child.kill();
                let _ = child.wait();
                return Err(format!("等待解密小进程握手失败：{e}"));
            }
            *guard = Some(RunningDecryptWorker {
                child,
                pipe,
                requests: 0,
            });
        }

        let Some(w) = guard.as_mut() else {
            return Err("解密小进程未就绪".to_string());
        };
        w.requests += 1;

        let dir_bytes = comp_dir.to_string_lossy().into_owned().into_bytes();
        let mut req = Vec::with_capacity(16 + dir_bytes.len() + encrypted.len());
        req.extend_from_slice(&JYDR_MAGIC.to_le_bytes());
        req.extend_from_slice(&CMD_DECRYPT.to_le_bytes());
        req.extend_from_slice(&(dir_bytes.len() as i32).to_le_bytes());
        req.extend_from_slice(&dir_bytes);
        req.extend_from_slice(&(encrypted.len() as i32).to_le_bytes());
        req.extend_from_slice(encrypted);

        let is_cancelled = || cancel.status() != 0;
        let roundtrip = (|| -> Result<String, String> {
            w.pipe
                .write_all(&req, Duration::from_secs(15), &is_cancelled)?;
            let mut hdr = [0u8; 9];
            w.pipe
                .read_exact(&mut hdr, Duration::from_secs(15), &is_cancelled)?;
            let magic = i32::from_le_bytes([hdr[0], hdr[1], hdr[2], hdr[3]]);
            if magic != JYDR_MAGIC {
                return Err("解密小进程返回无效帧魔数".to_string());
            }
            let status = hdr[4];
            let detail_len = i32::from_le_bytes([hdr[5], hdr[6], hdr[7], hdr[8]]);
            if !(0..=64 * 1024).contains(&detail_len) {
                return Err("解密诊断消息长度超限".to_string());
            }
            let mut detail_buf = vec![0u8; detail_len as usize];
            if !detail_buf.is_empty() {
                w.pipe
                    .read_exact(&mut detail_buf, Duration::from_secs(15), &is_cancelled)?;
            }
            let mut plain_len_buf = [0u8; 4];
            w.pipe
                .read_exact(&mut plain_len_buf, Duration::from_secs(15), &is_cancelled)?;
            let plain_len = i32::from_le_bytes(plain_len_buf);
            if !(0..=256 * 1024 * 1024).contains(&plain_len) {
                return Err("解密明文长度超限".to_string());
            }
            let mut plain_buf = vec![0u8; plain_len as usize];
            if !plain_buf.is_empty() {
                w.pipe
                    .read_exact(&mut plain_buf, Duration::from_secs(15), &is_cancelled)?;
            }
            let detail = String::from_utf8_lossy(&detail_buf).into_owned();
            if status != 0 || !looks_like_json(&plain_buf) {
                return Err(if detail.is_empty() {
                    format!("剪映组件解密未成功（status={status}）")
                } else {
                    detail
                });
            }
            String::from_utf8(plain_buf).map_err(|e| format!("解密结果 UTF-8 无效：{e}"))
        })();

        if roundtrip.is_err()
            && let Some(dead) = guard.take()
        {
            dead.shutdown();
        }
        roundtrip
    }

    fn discover_jianying_components(&self) -> Vec<PathBuf> {
        let mut roots = Vec::new();
        if let Ok(env_dirs) = std::env::var("MEDIATOOLS_JIANYING_COMPONENTS") {
            for part in env_dirs.split([';', '\n', '\r']) {
                let t = part.trim();
                if !t.is_empty() {
                    roots.push(PathBuf::from(t));
                }
            }
        }
        if let Some(local) = std::env::var_os("LOCALAPPDATA").map(PathBuf::from) {
            roots.push(local.join("JianyingPro").join("Apps"));
            roots.push(local.join("JianyingPro"));
            roots.push(local.join("Programs").join("JianyingPro"));
        }
        for env_k in ["ProgramFiles", "ProgramFiles(x86)", "ProgramW6432"] {
            if let Ok(p) = std::env::var(env_k) {
                roots.push(PathBuf::from(p).join("JianyingPro"));
            }
        }

        let mut found = Vec::new();
        for root in roots {
            collect_component_dirs(&root, 2, &mut found);
        }
        found.sort();
        found.dedup();
        if let Ok(pref) = self.preferred_component.lock()
            && let Some(p) = pref.as_ref()
            && let Some(pos) = found.iter().position(|x| x == p)
        {
            let first = found.remove(pos);
            found.insert(0, first);
        }
        found
    }
}

pub fn looks_like_json(bytes: &[u8]) -> bool {
    let slice = bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(bytes);
    slice
        .iter()
        .find(|&&b| !matches!(b, b' ' | b'\t' | b'\r' | b'\n'))
        .is_some_and(|&b| b == b'{' || b == b'[')
}

fn has_videoeditor_dll(dir: &Path) -> bool {
    let Ok(rd) = std::fs::read_dir(dir) else {
        return false;
    };
    for entry in rd.flatten() {
        if let Some(name) = entry.file_name().to_str() {
            let lc = name.to_ascii_lowercase();
            if lc == "videoeditor.dll" || lc.starts_with("videoeditor.dll_d_") {
                return true;
            }
        }
    }
    false
}

fn collect_component_dirs(dir: &Path, depth: usize, out: &mut Vec<PathBuf>) {
    if !dir.is_dir() {
        return;
    }
    if has_videoeditor_dll(dir) {
        out.push(dir.to_path_buf());
    }
    if depth == 0 {
        return;
    }
    if let Ok(rd) = std::fs::read_dir(dir) {
        for entry in rd.flatten() {
            let p = entry.path();
            if p.is_dir() {
                collect_component_dirs(&p, depth - 1, out);
            }
        }
    }
}
