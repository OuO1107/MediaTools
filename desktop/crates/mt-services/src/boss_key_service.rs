//! 老板键主程序客户端：通过命名管道与现行提权守护 `MediaTools.BossKeyAgent.exe` 通信（D3 原样保留守护进程）。

use mt_platform::{
    LocalWindowInfo, NamedPipeServer, PlatformBundle, current_process_start_ticks_utc,
    enumerate_top_level_windows, foreground_window_info, launch_elevated_uac,
};
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::Duration;

pub const MOD_ALT: u32 = 1;
pub const MOD_CTRL: u32 = 2;
pub const MOD_SHIFT: u32 = 4;
pub const MOD_WIN: u32 = 8;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct BossKeyChord {
    pub modifiers: u32,
    pub key: u32,
}

impl Default for BossKeyChord {
    fn default() -> Self {
        // 默认 Ctrl + Alt + H
        Self {
            modifiers: MOD_CTRL | MOD_ALT,
            key: 0x48,
        }
    }
}

impl BossKeyChord {
    pub fn is_valid(self) -> bool {
        if (self.modifiers & !15) != 0 || self.key < 8 || self.key > 0xFE {
            return false;
        }
        if matches!(
            self.key,
            0x10 | 0x11
                | 0x12
                | 0x1B
                | 0x5B
                | 0x5C
                | 0x7B
                | 0xA0
                | 0xA1
                | 0xA2
                | 0xA3
                | 0xA4
                | 0xA5
        ) {
            return false;
        }
        self.modifiers != 0 || (0x70..=0x87).contains(&self.key)
    }

    pub fn display_caps(self) -> Vec<(String, bool)> {
        let mut caps = Vec::new();
        if (self.modifiers & MOD_CTRL) != 0 {
            caps.push(("Ctrl".to_string(), false));
        }
        if (self.modifiers & MOD_ALT) != 0 {
            caps.push(("Alt".to_string(), false));
        }
        if (self.modifiers & MOD_SHIFT) != 0 {
            caps.push(("Shift".to_string(), false));
        }
        if (self.modifiers & MOD_WIN) != 0 {
            caps.push(("Win".to_string(), false));
        }
        let primary = match self.key {
            0x70..=0x87 => format!("F{}", self.key - 0x6F),
            0x30..=0x39 | 0x41..=0x5A => (self.key as u8 as char).to_string(),
            0x20 => "Space".to_string(),
            0x08 => "Backspace".to_string(),
            0x09 => "Tab".to_string(),
            0x0D => "Enter".to_string(),
            0x25 => "Left".to_string(),
            0x26 => "Up".to_string(),
            0x27 => "Right".to_string(),
            0x28 => "Down".to_string(),
            0xBA => ";".to_string(),
            0xBB => "=".to_string(),
            0xBC => ",".to_string(),
            0xBD => "-".to_string(),
            0xBE => ".".to_string(),
            0xBF => "/".to_string(),
            0xC0 => "`".to_string(),
            0xDB => "[".to_string(),
            0xDC => "\\".to_string(),
            0xDD => "]".to_string(),
            0xDE => "'".to_string(),
            k => format!("VK 0x{k:02X}"),
        };
        caps.push((primary, true));
        caps
    }

    pub fn display_string(self) -> String {
        self.display_caps()
            .into_iter()
            .map(|(label, _)| label)
            .collect::<Vec<_>>()
            .join(" + ")
    }
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct BossKeyBinding {
    pub id: String,
    #[serde(default)]
    pub process_path: String,
    #[serde(default)]
    pub process_start_ticks: i64,
    #[serde(default)]
    pub process_id: i32,
    #[serde(default)]
    pub handle: i64,
    #[serde(default)]
    pub title: String,
    #[serde(default)]
    pub class_name: String,
    #[serde(default, skip_serializing_if = "is_false")]
    pub needs_reselection: bool,
}

fn is_false(b: &bool) -> bool {
    !*b
}

impl BossKeyBinding {
    pub fn process_name(&self) -> String {
        Path::new(&self.process_path)
            .file_name()
            .and_then(|s| s.to_str())
            .unwrap_or(&self.process_path)
            .to_string()
    }

    pub fn from_local(info: LocalWindowInfo) -> Self {
        Self {
            id: uuid::Uuid::new_v4().simple().to_string(),
            process_path: info.process_path,
            process_start_ticks: info.process_start_ticks,
            process_id: info.process_id as i32,
            handle: info.handle as i64,
            title: info.title,
            class_name: info.class_name,
            needs_reselection: false,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct BossKeyOptions {
    #[serde(default = "default_true")]
    pub restore_on_exit: bool,
    #[serde(default)]
    pub hide_self: bool,
    #[serde(default)]
    pub hide_tray: bool,
    #[serde(default = "default_true")]
    pub match_by_process_name: bool,
    #[serde(default = "default_true")]
    pub pause_media: bool,
}

fn default_true() -> bool {
    true
}

impl Default for BossKeyOptions {
    fn default() -> Self {
        Self {
            restore_on_exit: true,
            hide_self: false,
            hide_tray: false,
            match_by_process_name: true,
            pause_media: true,
        }
    }
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct BossKeyPreset {
    pub id: String,
    pub name: String,
    #[serde(default)]
    pub target_windows: Vec<BossKeyBinding>,
}

/// 持久化在 `bosskey.json` 中的老板键配置（兼容旧版 WinUI PascalCase 字段）。
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct BossKeyPreferences {
    #[serde(default = "default_modifiers")]
    pub modifiers: u32,
    #[serde(default = "default_key")]
    pub key: u32,
    #[serde(default)]
    pub bindings: Vec<BossKeyBinding>,
    #[serde(default)]
    pub options: BossKeyOptions,
    #[serde(default)]
    pub presets: Vec<BossKeyPreset>,
    #[serde(default)]
    pub selected_preset_id: String,
}

fn default_modifiers() -> u32 {
    MOD_CTRL | MOD_ALT
}
fn default_key() -> u32 {
    0x48
}

impl Default for BossKeyPreferences {
    fn default() -> Self {
        Self {
            modifiers: default_modifiers(),
            key: default_key(),
            bindings: Vec::new(),
            options: BossKeyOptions::default(),
            presets: Vec::new(),
            selected_preset_id: String::new(),
        }
    }
}

impl BossKeyPreferences {
    pub fn chord(&self) -> BossKeyChord {
        let c = BossKeyChord {
            modifiers: self.modifiers,
            key: self.key,
        };
        if c.is_valid() {
            c
        } else {
            BossKeyChord::default()
        }
    }
}

/// 与 `BossKeyProtocol.cs` v2 完全一致的管道封包（PascalCase JSON + 4 字节 LE 长度前缀）。
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct BossKeyPacket {
    pub version: i32,
    pub id: i32,
    pub kind: String,
    pub modifiers: u32,
    pub key: u32,
    #[serde(default)]
    pub registered: bool,
    #[serde(default)]
    pub suspended: bool,
    #[serde(default)]
    pub hidden: bool,
    #[serde(default)]
    pub ok: bool,
    #[serde(default)]
    pub error: i32,
    #[serde(default)]
    pub detail: String,
    #[serde(default)]
    pub bindings: Vec<BossKeyBinding>,
    #[serde(default)]
    pub presets: Vec<BossKeyPreset>,
    #[serde(default)]
    pub selected_preset_id: String,
    #[serde(default)]
    pub candidates: Vec<BossKeyBinding>,
    #[serde(default)]
    pub options: BossKeyOptions,
    #[serde(default)]
    pub hidden_count: i32,
    #[serde(default, skip_serializing_if = "is_false")]
    pub more_candidates: bool,
}

impl BossKeyPacket {
    fn request(id: i32, kind: &str, chord: BossKeyChord) -> Self {
        Self {
            version: 2,
            id,
            kind: kind.to_string(),
            modifiers: chord.modifiers,
            key: chord.key,
            registered: false,
            suspended: false,
            hidden: false,
            ok: false,
            error: 0,
            detail: String::new(),
            bindings: Vec::new(),
            presets: Vec::new(),
            selected_preset_id: String::new(),
            candidates: Vec::new(),
            options: BossKeyOptions::default(),
            hidden_count: 0,
            more_candidates: false,
        }
    }
}

#[derive(Debug, Clone, Default)]
pub struct BossKeyStatusSnapshot {
    pub connected: bool,
    pub lifecycle: String,
    pub registered: bool,
    pub suspended: bool,
    pub hidden: bool,
    pub hidden_count: i32,
    pub error: i32,
    pub detail: String,
    pub active_chord: BossKeyChord,
}

struct ConnectedAgent {
    pipe: NamedPipeServer,
    next_id: i32,
}

pub struct BossKeyService {
    platform: PlatformBundle,
    agent: Mutex<Option<ConnectedAgent>>,
    status: Mutex<BossKeyStatusSnapshot>,
}

impl BossKeyService {
    pub fn new(platform: PlatformBundle) -> Self {
        Self {
            platform,
            agent: Mutex::new(None),
            status: Mutex::new(BossKeyStatusSnapshot {
                lifecycle: "未启动".to_string(),
                ..Default::default()
            }),
        }
    }

    pub fn status_snapshot(&self) -> BossKeyStatusSnapshot {
        self.status.lock().map(|g| g.clone()).unwrap_or_default()
    }

    pub fn preferences_path(&self) -> PathBuf {
        self.platform.paths.bosskey_dir().join("bosskey.json")
    }

    pub fn load_preferences(&self) -> BossKeyPreferences {
        let path = self.preferences_path();
        std::fs::read_to_string(&path)
            .ok()
            .and_then(|s| serde_json::from_str::<BossKeyPreferences>(&s).ok())
            .unwrap_or_default()
    }

    pub fn save_preferences(&self, prefs: &BossKeyPreferences) -> Result<(), String> {
        let path = self.preferences_path();
        if let Some(parent) = path.parent() {
            std::fs::create_dir_all(parent).map_err(|e| format!("创建老板键目录失败：{e}"))?;
        }
        let json = serde_json::to_string_pretty(prefs).map_err(|e| e.to_string())?;
        let tmp = path.with_extension("json.tmp");
        std::fs::write(&tmp, json).map_err(|e| format!("写入老板键配置失败：{e}"))?;
        if path.exists() {
            let _ = std::fs::remove_file(&path);
        }
        std::fs::rename(&tmp, &path).map_err(|e| format!("更新老板键配置失败：{e}"))
    }

    pub fn locate_agent_exe(&self) -> Option<PathBuf> {
        crate::process_locate::locate_self_contained_process(
            &self.platform.paths.base_directory,
            "bosskey",
            "MediaTools.BossKeyAgent.exe",
        )
    }

    /// 启动并握手现行 `MediaTools.BossKeyAgent.exe`（经 `--params-file` 交接并支持计划任务免 UAC 或 runas 提权）。
    pub fn start_agent(
        &self,
        main_hwnd: isize,
        prefs: &BossKeyPreferences,
    ) -> Result<BossKeyStatusSnapshot, String> {
        let Some(exe) = self.locate_agent_exe() else {
            return Err("未找到 MediaTools.BossKeyAgent.exe，请确认预览包完整。".to_string());
        };
        let pipe_name = format!("mediatools.bosskey.{}", uuid::Uuid::new_v4().simple());
        let pipe = NamedPipeServer::create(&pipe_name)?;

        let handoff_dir = self.platform.paths.bosskey_dir();
        let _ = std::fs::create_dir_all(&handoff_dir);
        let handoff_path = handoff_dir.join("bosskey-launch.json");
        let params_json = serde_json::json!({
            "pipeName": pipe_name,
            "mainPid": std::process::id() as i32,
            "mainStartTicksUtc": current_process_start_ticks_utc(),
            "mainHwnd": main_hwnd.max(1) as i64,
        })
        .to_string();
        std::fs::write(&handoff_path, params_json)
            .map_err(|e| format!("写入老板键交接参数失败：{e}"))?;

        if let Ok(mut st) = self.status.lock() {
            st.lifecycle = "启动中".to_string();
        }

        let args = format!("--params-file \"{}\"", handoff_path.display());
        let working_dir = exe.parent().unwrap_or(&handoff_dir);
        let attempt = (|| -> Result<BossKeyStatusSnapshot, String> {
            launch_elevated_uac(&exe, &args, working_dir)?;
            self.handshake(pipe, prefs, Duration::from_secs(25))
        })();

        if let Err(err) = &attempt {
            self.reset_after_start_failure(err);
        }
        attempt
    }

    /// B2/B3：启动失败（提权被拒、握手超时、通信失败）后统一回到「未启动」一致态。
    fn reset_after_start_failure(&self, err: &str) {
        if let Ok(mut a) = self.agent.lock() {
            *a = None;
        }
        if let Ok(mut st) = self.status.lock() {
            st.connected = false;
            st.registered = false;
            st.suspended = false;
            st.hidden = false;
            st.hidden_count = 0;
            st.lifecycle = "未启动".to_string();
            st.detail = err.to_string();
        }
    }

    /// 等待守护进程连接并完成 hello/status 握手；超时或回复异常返回错误。
    fn handshake(
        &self,
        mut pipe: NamedPipeServer,
        prefs: &BossKeyPreferences,
        connect_timeout: Duration,
    ) -> Result<BossKeyStatusSnapshot, String> {
        pipe.wait_connect(connect_timeout, &|| false)?;
        let mut hello = BossKeyPacket::request(1, "hello", prefs.chord());
        hello.bindings = prefs.bindings.clone();
        hello.presets = prefs.presets.clone();
        hello.selected_preset_id = prefs.selected_preset_id.clone();
        hello.options = prefs.options.clone();

        write_packet(&pipe, &hello)?;
        let resp = read_status_packet(&pipe, 1, false)?;
        let snap = packet_to_snapshot(&resp, true);

        if let Ok(mut a) = self.agent.lock() {
            *a = Some(ConnectedAgent { pipe, next_id: 2 });
        }
        if let Ok(mut st) = self.status.lock() {
            *st = snap.clone();
        }
        Ok(snap)
    }

    pub fn send_command(
        &self,
        kind: &str,
        chord: BossKeyChord,
        prefs: Option<&BossKeyPreferences>,
    ) -> Result<(BossKeyStatusSnapshot, Vec<BossKeyBinding>), String> {
        let mut guard = self
            .agent
            .lock()
            .map_err(|_| "老板键会话锁异常".to_string())?;
        let Some(conn) = guard.as_mut() else {
            return Err("老板键守护未连接".to_string());
        };
        let id = conn.next_id;
        conn.next_id += 1;

        let mut req = BossKeyPacket::request(id, kind, chord);
        if kind == "configure"
            && let Some(p) = prefs
        {
            req.bindings = p.bindings.clone();
            req.presets = p.presets.clone();
            req.selected_preset_id = p.selected_preset_id.clone();
            req.options = p.options.clone();
        }

        let res = (|| -> Result<BossKeyPacket, String> {
            write_packet(&conn.pipe, &req)?;
            read_status_packet(&conn.pipe, id, kind == "enumerate")
        })();

        match res {
            Ok(resp) => {
                let connected = kind != "stop";
                let snap = packet_to_snapshot(&resp, connected);
                if !connected {
                    *guard = None;
                }
                if let Ok(mut st) = self.status.lock() {
                    *st = snap.clone();
                }
                Ok((snap, resp.candidates))
            }
            Err(err) => {
                *guard = None;
                if let Ok(mut st) = self.status.lock() {
                    st.connected = false;
                    st.lifecycle = "连接中断".to_string();
                    st.detail = err.clone();
                }
                Err(err)
            }
        }
    }

    pub fn stop_agent(&self) {
        let chord = self.load_preferences().chord();
        let _ = self.send_command("stop", chord, None);
        if let Ok(mut g) = self.agent.lock() {
            *g = None;
        }
        if let Ok(mut st) = self.status.lock() {
            st.connected = false;
            st.hidden = false;
            st.hidden_count = 0;
            st.suspended = false;
            st.registered = false;
            st.lifecycle = "未启动".to_string();
        }
    }

    /// 枚举候选窗口：已连接守护时走守护进程（含提权窗口），未连接时回落本机 `EnumWindows`。
    pub fn enumerate_windows(&self) -> Vec<BossKeyBinding> {
        let chord = self.load_preferences().chord();
        if let Ok((_, cands)) = self.send_command("enumerate", chord, None) {
            return cands;
        }
        enumerate_top_level_windows()
            .into_iter()
            .map(BossKeyBinding::from_local)
            .collect()
    }

    /// 捕获当前前台窗口（用于「3 秒追加前台」）。
    pub fn capture_foreground_window(&self) -> Option<BossKeyBinding> {
        let chord = self.load_preferences().chord();
        if let Ok((_, cands)) = self.send_command("foreground", chord, None)
            && let Some(first) = cands.into_iter().next()
        {
            return Some(first);
        }
        foreground_window_info().map(BossKeyBinding::from_local)
    }
}

fn write_packet(pipe: &NamedPipeServer, packet: &BossKeyPacket) -> Result<(), String> {
    let bytes = serde_json::to_vec(packet).map_err(|e| format!("序列化老板键包失败：{e}"))?;
    if bytes.len() > 1024 * 1024 {
        return Err("老板键消息超过 1 MiB 上限".to_string());
    }
    let len_le = (bytes.len() as i32).to_le_bytes();
    pipe.write_all(&len_le, Duration::from_secs(4), &|| false)?;
    pipe.write_all(&bytes, Duration::from_secs(4), &|| false)
}

fn read_one_packet(pipe: &NamedPipeServer) -> Result<BossKeyPacket, String> {
    let mut len_buf = [0u8; 4];
    pipe.read_exact(&mut len_buf, Duration::from_secs(6), &|| false)?;
    let len = i32::from_le_bytes(len_buf);
    if !(2..=1024 * 1024).contains(&len) {
        return Err(format!("老板键消息长度无效：{len}"));
    }
    let mut body = vec![0u8; len as usize];
    pipe.read_exact(&mut body, Duration::from_secs(6), &|| false)?;
    serde_json::from_slice(&body).map_err(|e| format!("解析老板键回复失败：{e}"))
}

fn read_status_packet(
    pipe: &NamedPipeServer,
    expected_id: i32,
    allow_pages: bool,
) -> Result<BossKeyPacket, String> {
    let mut first = read_one_packet(pipe)?;
    if first.kind != "status" || first.id != expected_id {
        return Err("老板键回复类型或序号不匹配".to_string());
    }
    if !first.more_candidates {
        return Ok(first);
    }
    if !allow_pages {
        return Err("非枚举命令不应返回分页候选".to_string());
    }
    let mut all = first.candidates.clone();
    loop {
        let next = read_one_packet(pipe)?;
        if next.kind != "status" || next.id != expected_id {
            return Err("老板键分页序号不匹配".to_string());
        }
        all.extend(next.candidates);
        if !next.more_candidates || all.len() >= 128 {
            break;
        }
    }
    first.candidates = all;
    first.more_candidates = false;
    Ok(first)
}

fn packet_to_snapshot(p: &BossKeyPacket, connected: bool) -> BossKeyStatusSnapshot {
    let lifecycle = if !connected {
        "未启动"
    } else if p.error == 997 {
        "处理中"
    } else if p.hidden {
        "已隐藏"
    } else if p.suspended {
        "已暂停"
    } else if p.registered {
        "守护中"
    } else {
        "未注册"
    };
    BossKeyStatusSnapshot {
        connected,
        lifecycle: lifecycle.to_string(),
        registered: p.registered,
        suspended: p.suspended,
        hidden: p.hidden,
        hidden_count: p.hidden_count,
        error: p.error,
        detail: p.detail.clone(),
        active_chord: BossKeyChord {
            modifiers: p.modifiers,
            key: p.key,
        },
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn fresh_service(tag: &str) -> (BossKeyService, PathBuf) {
        let root = std::env::temp_dir().join(format!(
            "mt-bosskey-{tag}-{}",
            uuid::Uuid::new_v4().simple()
        ));
        let _ = std::fs::create_dir_all(&root);
        (
            BossKeyService::new(PlatformBundle::fake(root.clone())),
            root,
        )
    }

    #[test]
    fn start_agent_missing_exe_resets_to_not_started() {
        let (svc, root) = fresh_service("missing");
        let prefs = BossKeyPreferences::default();
        let err = svc
            .start_agent(1, &prefs)
            .expect_err("缺少守护程序必须报错");
        assert!(
            err.contains("未找到 MediaTools.BossKeyAgent.exe"),
            "错误应说明缺少守护程序：{err}"
        );
        let snap = svc.status_snapshot();
        assert!(!snap.connected);
        assert!(!snap.registered);
        assert!(!snap.suspended);
        assert!(!snap.hidden);
        assert_eq!(snap.lifecycle, "未启动");
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn handshake_timeout_resets_to_not_started() {
        let (svc, root) = fresh_service("timeout");
        let prefs = BossKeyPreferences::default();
        let pipe_name = format!("mediatools.bosskey.test.{}", uuid::Uuid::new_v4().simple());
        let pipe = NamedPipeServer::create(&pipe_name).expect("创建测试管道");
        let started = std::time::Instant::now();
        let err = svc
            .handshake(pipe, &prefs, Duration::from_millis(120))
            .expect_err("无守护进程连接应握手超时");
        assert!(
            err.contains("超时") || err.contains("等待管道"),
            "超时错误应可识别：{err}"
        );
        assert!(
            started.elapsed() < Duration::from_secs(3),
            "测试用短握手超时应快速返回"
        );
        svc.reset_after_start_failure(&err);
        let snap = svc.status_snapshot();
        assert!(!snap.connected);
        assert!(!snap.registered);
        assert!(!snap.suspended);
        assert!(!snap.hidden);
        assert_eq!(snap.hidden_count, 0);
        assert_eq!(snap.lifecycle, "未启动");
        assert_eq!(snap.detail, err);
        let _ = std::fs::remove_dir_all(&root);
    }
}
