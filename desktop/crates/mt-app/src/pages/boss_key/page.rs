use crate::app_state::AppState;
use crate::pages::{NavParam, StudioPage};
use crate::shell::toast::{ToastSeverity, ToastSpec};
use gpui_kit::{
    App, AppContext as _, Context, Entity, FocusHandle, Focusable, KeyDownEvent, Subscription,
    Task, Window,
};
use mt_services::{
    BossKeyBinding, BossKeyChord, BossKeyPreferences, BossKeyPreset, BossKeyStatusSnapshot,
    MOD_ALT, MOD_CTRL, MOD_SHIFT, MOD_WIN,
};
use mt_ui::{InputEvent, InputState, NoticeSeverity};
use std::collections::HashSet;
use std::time::Duration;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PickerSortMode {
    SelectedFirst,
    ProcessName,
}

pub struct BossKeyPage {
    pub focus_handle: FocusHandle,

    pub prefs: BossKeyPreferences,
    pub status: BossKeyStatusSnapshot,
    pub recording_hotkey: bool,
    pub countdown_seconds: Option<u8>,
    pub active_preset_id: Option<String>,

    // 预设名称输入
    pub preset_name_text: String,
    pub preset_name_input: Entity<InputState>,

    // 窗口选择器模态框
    pub picker_open: bool,
    pub picker_windows: Vec<BossKeyBinding>,
    pub picker_search_text: String,
    pub picker_search_input: Entity<InputState>,
    pub picker_sort: PickerSortMode,

    pub status_notice: Option<(NoticeSeverity, String, String)>,
    pub is_busy: bool,

    initialized: bool,
    _subs: Vec<Subscription>,
    status_poller: Option<Task<()>>,
    countdown_task: Option<Task<()>>,
    cmd_task: Option<Task<()>>,
}

impl BossKeyPage {
    pub fn new(window: &mut Window, cx: &mut Context<Self>) -> Self {
        let focus_handle = cx.focus_handle();
        let preset_name_input =
            cx.new(|cx| InputState::new(window, cx).placeholder("输入场景预设名称，如 办公模式"));
        let picker_search_input =
            cx.new(|cx| InputState::new(window, cx).placeholder("按窗口标题或进程名筛选…"));

        let mut subs = Vec::new();
        subs.push(
            cx.subscribe_in(&preset_name_input, window, |this, state, ev, _, cx| {
                if matches!(ev, InputEvent::Change) {
                    this.preset_name_text = state.read(cx).value().to_string();
                    cx.notify();
                }
            }),
        );
        subs.push(
            cx.subscribe_in(&picker_search_input, window, |this, state, ev, _, cx| {
                if matches!(ev, InputEvent::Change) {
                    this.picker_search_text = state.read(cx).value().to_string();
                    cx.notify();
                }
            }),
        );

        Self {
            focus_handle,
            prefs: BossKeyPreferences::default(),
            status: BossKeyStatusSnapshot {
                lifecycle: "未启动".to_string(),
                ..Default::default()
            },
            recording_hotkey: false,
            countdown_seconds: None,
            active_preset_id: None,
            preset_name_text: String::new(),
            preset_name_input,
            picker_open: false,
            picker_windows: Vec::new(),
            picker_search_text: String::new(),
            picker_search_input,
            picker_sort: PickerSortMode::SelectedFirst,
            status_notice: None,
            is_busy: false,
            initialized: false,
            _subs: subs,
            status_poller: None,
            countdown_task: None,
            cmd_task: None,
        }
    }

    pub fn is_agent_running(&self) -> bool {
        self.status.connected
            || matches!(
                self.status.lifecycle.as_str(),
                "运行中" | "启动中" | "Running" | "Hidden" | "Starting"
            )
    }

    pub fn save_prefs(&mut self, cx: &mut Context<Self>) {
        if let Err(err) = cx
            .global::<AppState>()
            .boss_key
            .save_preferences(&self.prefs)
        {
            self.status_notice = Some((NoticeSeverity::Error, "保存老板键配置失败".into(), err));
        }
    }

    pub fn start_recording_hotkey(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        self.recording_hotkey = !self.recording_hotkey;
        if self.recording_hotkey {
            window.focus(&self.focus_handle, cx);
        }
        cx.notify();
    }

    pub fn handle_key_down(
        &mut self,
        ev: &KeyDownEvent,
        _window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if !self.recording_hotkey {
            return;
        }
        cx.stop_propagation();
        let key = ev.keystroke.key.as_str();
        if key == "escape" {
            self.recording_hotkey = false;
            cx.notify();
            return;
        }
        let Some(vk) = key_name_to_vk(key) else {
            return;
        };
        let mut mods = 0u32;
        if ev.keystroke.modifiers.alt {
            mods |= MOD_ALT;
        }
        if ev.keystroke.modifiers.control {
            mods |= MOD_CTRL;
        }
        if ev.keystroke.modifiers.shift {
            mods |= MOD_SHIFT;
        }
        if ev.keystroke.modifiers.platform {
            mods |= MOD_WIN;
        }
        let chord = BossKeyChord {
            modifiers: mods,
            key: vk,
        };
        if !chord.is_valid() {
            AppState::toast(
                ToastSpec::new(
                    "热键必须包含至少一个修饰键（Ctrl/Alt/Shift/Win）或功能键 F1~F12",
                    ToastSeverity::Warning,
                ),
                cx,
            );
            return;
        }
        self.prefs.modifiers = chord.modifiers;
        self.prefs.key = chord.key;
        self.recording_hotkey = false;
        self.save_prefs(cx);
        AppState::toast(
            ToastSpec::new(
                format!("已录制热键：{}", chord.display_string()),
                ToastSeverity::Success,
            ),
            cx,
        );
        cx.notify();
    }

    pub fn start_agent(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_busy {
            return;
        }
        let (svc, main_hwnd) = {
            let s = cx.global::<AppState>();
            (
                s.boss_key.clone(),
                s.main_hwnd.load(std::sync::atomic::Ordering::Acquire),
            )
        };
        let prefs = self.prefs.clone();
        self.is_busy = true;
        self.status_notice = None;
        cx.notify();

        let task = cx.spawn_in(window, async move |this, cx| {
            let res = cx
                .background_executor()
                .spawn(async move {
                    let _ = svc.save_preferences(&prefs);
                    svc.start_agent(main_hwnd, &prefs)
                })
                .await;
            let _ = this.update(cx, |page, cx| {
                page.is_busy = false;
                page.status = cx.global::<AppState>().boss_key.status_snapshot();
                match res {
                    Ok(snap) => {
                        let msg = if snap.detail.is_empty() {
                            format!("老板键守护已就绪（{}）", snap.lifecycle)
                        } else {
                            snap.detail
                        };
                        page.status_notice = Some((
                            NoticeSeverity::Success,
                            "老板键守护已启动".into(),
                            msg.clone(),
                        ));
                        AppState::toast(ToastSpec::new(msg, ToastSeverity::Success), cx);
                    }
                    Err(err) => {
                        // B2：失败后守住「未启动」一致态（徽章、按钮、左卡、报错条同源）。
                        if page.status.connected
                            || matches!(
                                page.status.lifecycle.as_str(),
                                "启动中" | "Running" | "Hidden" | "Starting" | "提权被拒"
                            )
                        {
                            page.status.connected = false;
                            page.status.registered = false;
                            page.status.suspended = false;
                            page.status.hidden = false;
                            page.status.hidden_count = 0;
                            page.status.lifecycle = "未启动".to_string();
                        }
                        page.status.detail = err.clone();
                        page.status_notice = Some((
                            NoticeSeverity::Error,
                            "启动守护进程失败".into(),
                            err.clone(),
                        ));
                        AppState::toast(ToastSpec::new(err, ToastSeverity::Error), cx);
                    }
                }
                cx.notify();
            });
        });
        self.cmd_task = Some(task);
    }

    pub fn stop_agent(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_busy {
            return;
        }
        let svc = cx.global::<AppState>().boss_key.clone();
        self.is_busy = true;
        // B3：停止/复位守护时同步清除先前的启动失败/操作错误横幅。
        self.status_notice = None;
        cx.notify();

        let task = cx.spawn_in(window, async move |this, cx| {
            cx.background_executor()
                .spawn(async move {
                    svc.stop_agent();
                })
                .await;
            let _ = this.update(cx, |page, cx| {
                page.is_busy = false;
                page.status = cx.global::<AppState>().boss_key.status_snapshot();
                page.status_notice = None;
                AppState::toast(
                    ToastSpec::new("已停止老板键守护并恢复窗口", ToastSeverity::Info),
                    cx,
                );
                cx.notify();
            });
        });
        self.cmd_task = Some(task);
    }

    pub fn send_agent_action(
        &mut self,
        action: &'static str,
        label: &'static str,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if self.is_busy {
            return;
        }
        let svc = cx.global::<AppState>().boss_key.clone();
        let prefs = self.prefs.clone();
        let chord = prefs.chord();
        self.is_busy = true;
        cx.notify();

        let task = cx.spawn_in(window, async move |this, cx| {
            let res = cx
                .background_executor()
                .spawn(async move {
                    if action == "configure" {
                        let _ = svc.save_preferences(&prefs);
                    }
                    svc.send_command(action, chord, Some(&prefs))
                })
                .await;
            let _ = this.update(cx, |page, cx| {
                page.is_busy = false;
                page.status = cx.global::<AppState>().boss_key.status_snapshot();
                match res {
                    Ok((snap, _)) => {
                        let msg = if snap.detail.is_empty() {
                            format!("{label}成功")
                        } else {
                            snap.detail
                        };
                        AppState::toast(ToastSpec::new(msg, ToastSeverity::Success), cx);
                    }
                    Err(err) => {
                        page.status_notice =
                            Some((NoticeSeverity::Error, format!("{label}失败"), err.clone()));
                        AppState::toast(ToastSpec::new(err, ToastSeverity::Error), cx);
                    }
                }
                cx.notify();
            });
        });
        self.cmd_task = Some(task);
    }

    pub fn open_window_picker(&mut self, cx: &mut Context<Self>) {
        self.picker_windows = cx.global::<AppState>().boss_key.enumerate_windows();
        self.picker_open = true;
        cx.notify();
    }

    pub fn toggle_binding(&mut self, item: BossKeyBinding, cx: &mut Context<Self>) {
        if let Some(pos) = self
            .prefs
            .bindings
            .iter()
            .position(|b| b.id == item.id || (b.handle != 0 && b.handle == item.handle))
        {
            self.prefs.bindings.remove(pos);
        } else {
            self.prefs.bindings.push(item);
        }
        self.save_prefs(cx);
        cx.notify();
    }

    pub fn remove_binding(&mut self, id: &str, cx: &mut Context<Self>) {
        self.prefs.bindings.retain(|b| b.id != id);
        self.save_prefs(cx);
        cx.notify();
    }

    pub fn start_foreground_capture(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.countdown_seconds.is_some() {
            return;
        }
        self.countdown_seconds = Some(3);
        cx.notify();

        let task = cx.spawn_in(window, async move |this, cx| {
            for remain in [3u8, 2, 1] {
                let _ = this.update(cx, |page, cx| {
                    page.countdown_seconds = Some(remain);
                    cx.notify();
                });
                cx.background_executor().timer(Duration::from_secs(1)).await;
            }
            let _ = this.update(cx, |page, cx| {
                page.countdown_seconds = None;
                let captured = cx.global::<AppState>().boss_key.capture_foreground_window();
                match captured {
                    Some(b) => {
                        let title = b.title.clone();
                        if !page
                            .prefs
                            .bindings
                            .iter()
                            .any(|x| x.handle == b.handle && b.handle != 0)
                        {
                            page.prefs.bindings.push(b);
                            page.save_prefs(cx);
                        }
                        AppState::toast(
                            ToastSpec::new(
                                format!("已捕获前台窗口：{title}"),
                                ToastSeverity::Success,
                            ),
                            cx,
                        );
                    }
                    None => {
                        AppState::toast(
                            ToastSpec::new("未捕获到可绑定的外部窗口", ToastSeverity::Warning),
                            cx,
                        );
                    }
                }
                cx.notify();
            });
        });
        self.countdown_task = Some(task);
    }

    pub fn filtered_picker_windows(&self) -> Vec<(BossKeyBinding, bool)> {
        let bound_ids: HashSet<&str> = self.prefs.bindings.iter().map(|b| b.id.as_str()).collect();
        let bound_hwnds: HashSet<i64> = self
            .prefs
            .bindings
            .iter()
            .filter(|b| b.handle != 0)
            .map(|b| b.handle)
            .collect();
        let needle = self.picker_search_text.trim().to_ascii_lowercase();

        let mut list: Vec<(BossKeyBinding, bool)> = self
            .picker_windows
            .iter()
            .filter(|w| {
                needle.is_empty()
                    || w.title.to_ascii_lowercase().contains(&needle)
                    || w.process_name().to_ascii_lowercase().contains(&needle)
            })
            .map(|w| {
                let is_sel = bound_ids.contains(w.id.as_str())
                    || (w.handle != 0 && bound_hwnds.contains(&w.handle));
                (w.clone(), is_sel)
            })
            .collect();

        match self.picker_sort {
            PickerSortMode::SelectedFirst => {
                list.sort_by(|a, b| {
                    b.1.cmp(&a.1)
                        .then_with(|| a.0.process_name().cmp(&b.0.process_name()))
                        .then_with(|| a.0.title.cmp(&b.0.title))
                });
            }
            PickerSortMode::ProcessName => {
                list.sort_by(|a, b| {
                    a.0.process_name()
                        .cmp(&b.0.process_name())
                        .then_with(|| a.0.title.cmp(&b.0.title))
                });
            }
        }
        list
    }

    pub fn save_preset(&mut self, cx: &mut Context<Self>) {
        let name = self.preset_name_text.trim().to_string();
        if name.is_empty() {
            AppState::toast(ToastSpec::new("请输入预设名称", ToastSeverity::Warning), cx);
            return;
        }
        let id = uuid::Uuid::new_v4().to_string();
        let preset = BossKeyPreset {
            id: id.clone(),
            name: name.clone(),
            target_windows: self.prefs.bindings.clone(),
        };
        self.prefs.presets.push(preset);
        self.active_preset_id = Some(id.clone());
        self.prefs.selected_preset_id = id;
        self.save_prefs(cx);
        AppState::toast(
            ToastSpec::new(format!("已保存预设「{name}」"), ToastSeverity::Success),
            cx,
        );
        cx.notify();
    }

    pub fn apply_preset(&mut self, id: &str, window: &mut Window, cx: &mut Context<Self>) {
        let Some(preset) = self.prefs.presets.iter().find(|p| p.id == id).cloned() else {
            return;
        };
        self.active_preset_id = Some(preset.id.clone());
        self.prefs.selected_preset_id = preset.id.clone();
        self.prefs.bindings = preset.target_windows;
        self.preset_name_text = preset.name.clone();
        self.preset_name_input
            .update(cx, |s, cx| s.set_value(preset.name.clone(), window, cx));
        self.save_prefs(cx);
        AppState::toast(
            ToastSpec::new(
                format!("已加载场景预设「{}」", preset.name),
                ToastSeverity::Info,
            ),
            cx,
        );
        cx.notify();
    }

    pub fn rename_active_preset(&mut self, cx: &mut Context<Self>) {
        let Some(active_id) = self.active_preset_id.clone() else {
            return;
        };
        let new_name = self.preset_name_text.trim().to_string();
        if new_name.is_empty() {
            return;
        }
        if let Some(p) = self.prefs.presets.iter_mut().find(|p| p.id == active_id) {
            p.name = new_name.clone();
            self.save_prefs(cx);
            AppState::toast(
                ToastSpec::new(
                    format!("预设已重命名为「{new_name}」"),
                    ToastSeverity::Success,
                ),
                cx,
            );
            cx.notify();
        }
    }

    pub fn delete_active_preset(&mut self, cx: &mut Context<Self>) {
        let Some(active_id) = self.active_preset_id.take() else {
            return;
        };
        self.prefs.presets.retain(|p| p.id != active_id);
        self.save_prefs(cx);
        AppState::toast(ToastSpec::new("已删除场景预设", ToastSeverity::Info), cx);
        cx.notify();
    }

    fn start_status_poller(&mut self, cx: &mut Context<Self>) {
        if self.status_poller.is_some() {
            return;
        }
        let task = cx.spawn(async move |this, cx| {
            loop {
                cx.background_executor().timer(Duration::from_secs(1)).await;
                let keep = this.update(cx, |page, cx| {
                    let next = cx.global::<AppState>().boss_key.status_snapshot();
                    if next.lifecycle != page.status.lifecycle
                        || next.connected != page.status.connected
                        || next.hidden != page.status.hidden
                        || next.hidden_count != page.status.hidden_count
                        || next.detail != page.status.detail
                    {
                        page.status = next;
                        cx.notify();
                    }
                });
                if keep.is_err() {
                    break;
                }
            }
        });
        self.status_poller = Some(task);
    }
}

fn key_name_to_vk(key: &str) -> Option<u32> {
    let lower = key.to_ascii_lowercase();
    if lower.len() == 1 {
        let b = lower.as_bytes()[0];
        if b.is_ascii_lowercase() {
            return Some((b - b'a' + 0x41) as u32);
        }
        if b.is_ascii_digit() {
            return Some(b as u32);
        }
        return match b {
            b'`' | b'~' => Some(0xC0),
            b'-' => Some(0xBD),
            b'=' => Some(0xBB),
            b'[' => Some(0xDB),
            b']' => Some(0xDD),
            b'\\' => Some(0xDC),
            b';' => Some(0xBA),
            b'\'' => Some(0xDE),
            b',' => Some(0xBC),
            b'.' => Some(0xBE),
            b'/' => Some(0xBF),
            _ => None,
        };
    }
    match lower.as_str() {
        "f1" => Some(0x70),
        "f2" => Some(0x71),
        "f3" => Some(0x72),
        "f4" => Some(0x73),
        "f5" => Some(0x74),
        "f6" => Some(0x75),
        "f7" => Some(0x76),
        "f8" => Some(0x77),
        "f9" => Some(0x78),
        "f10" => Some(0x79),
        "f11" => Some(0x7A),
        "f12" => Some(0x7B),
        "space" => Some(0x20),
        "tab" => Some(0x09),
        "enter" => Some(0x0D),
        "backspace" => Some(0x08),
        "insert" => Some(0x2D),
        "delete" => Some(0x2E),
        "home" => Some(0x24),
        "end" => Some(0x23),
        "pageup" => Some(0x21),
        "pagedown" => Some(0x22),
        "pause" => Some(0x13),
        _ => None,
    }
}

impl Focusable for BossKeyPage {
    fn focus_handle(&self, _cx: &App) -> FocusHandle {
        self.focus_handle.clone()
    }
}

impl StudioPage for BossKeyPage {
    fn on_enter(&mut self, _param: Option<NavParam>, window: &mut Window, cx: &mut Context<Self>) {
        window.focus(&self.focus_handle, cx);
        if !self.initialized {
            self.initialized = true;
            self.prefs = cx.global::<AppState>().boss_key.load_preferences();
        }
        self.status = cx.global::<AppState>().boss_key.status_snapshot();
        self.start_status_poller(cx);
        cx.notify();
    }

    fn on_leave(&mut self, cx: &mut Context<Self>) {
        self.recording_hotkey = false;
        self.status_poller = None;
        self.countdown_task = None;
        self.countdown_seconds = None;
        cx.notify();
    }

    fn blocks_shell_shortcuts(&self, cx: &App) -> bool {
        self.recording_hotkey
            || !self.preset_name_input.read(cx).value().is_empty() && self.picker_open
    }
}
