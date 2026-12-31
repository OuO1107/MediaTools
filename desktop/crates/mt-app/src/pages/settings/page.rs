use crate::app_state::{APP_VERSION, AppState};
use crate::pages::asset_parser::ParserAccountModal;
use crate::pages::{NavParam, PageId, StudioPage};
use crate::shell::toast::{ToastSeverity, ToastSpec};
use gpui_kit::{
    AppContext as _, ClipboardItem, Context, Entity, ScrollHandle, SharedString, Subscription,
    Task, Window, point, px,
};
use mt_contract::settings::InvalidPathItem;
use mt_platform::{FileFilter, UiFontOption};
use mt_services::{
    McpConnectionStatus, ParserThumbCacheUsage, SettingsDocument, ToolRuntimeStatus,
    UpdateCheckResult, UpdateCheckState, build_ai_setup_prompt, build_mcp_cli_commands,
    build_mcp_json_config, build_skill_markdown, read_mcp_status,
};
use mt_ui::{
    ACCENT_PRESETS, ConfirmSpec, IndexPath, InputEvent, InputState, SearchableVec, SelectEvent,
    SelectState, confirm, parse_hex_rgb,
};
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::rc::Rc;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SettingsSection {
    Update,
    Appearance,
    Tools,
    Workspace,
    Backup,
    AiAccess,
    About,
}

impl SettingsSection {
    pub const ALL: [SettingsSection; 7] = [
        Self::Update,
        Self::Appearance,
        Self::Tools,
        Self::Workspace,
        Self::Backup,
        Self::AiAccess,
        Self::About,
    ];

    pub const fn key(self) -> &'static str {
        match self {
            Self::Update => "update",
            Self::Appearance => "appearance",
            Self::Tools => "tools",
            Self::Workspace => "workspace",
            Self::Backup => "backup",
            Self::AiAccess => "ai",
            Self::About => "about",
        }
    }

    pub fn from_key(key: &str) -> Option<Self> {
        Self::ALL
            .into_iter()
            .find(|s| s.key().eq_ignore_ascii_case(key))
    }

    pub const fn title(self) -> &'static str {
        match self {
            Self::Update => "应用更新",
            Self::Appearance => "外观与常规",
            Self::Tools => "外部工具",
            Self::Workspace => "工作区与命名",
            Self::Backup => "配置备份与迁移",
            Self::AiAccess => "AI 与 MCP 接入",
            Self::About => "关于",
        }
    }

    pub const fn index(self) -> usize {
        match self {
            Self::Update => 0,
            Self::Appearance => 1,
            Self::Tools => 2,
            Self::Workspace => 3,
            Self::Backup => 4,
            Self::AiAccess => 5,
            Self::About => 6,
        }
    }

    pub const fn jump_id(self) -> &'static str {
        match self {
            Self::Update => "SettingsJumpUpdate",
            Self::Appearance => "SettingsJumpAppearance",
            Self::Tools => "SettingsJumpTools",
            Self::Workspace => "SettingsJumpWorkspace",
            Self::Backup => "SettingsJumpBackup",
            Self::AiAccess => "SettingsJumpAiAccess",
            Self::About => "SettingsJumpAbout",
        }
    }
}

pub const INTERVAL_HOURS: &[i32] = &[1, 6, 12, 24, 168];
pub const INTERVAL_LABELS: &[&str] =
    &["每 1 小时", "每 6 小时", "每 12 小时", "每 24 小时", "每周"];

pub const OPEN_SOURCE_CREDITS: &[(&str, &str)] = &[
    ("FFmpeg / FFprobe", "LGPL / GPL — 音视频编解码与无损封装"),
    ("libmpv", "LGPL / GPL — 高性能硬件视频播放"),
    ("ONNX Runtime", "MIT — 本地照片方向与模型推理"),
    ("GPUI / gpui-fast", "Apache-2.0 — GPU 加速桌面渲染框架"),
    ("gpui-kit", "Apache-2.0 — 桌面组件库与无障碍支持"),
    ("Lucide Icons", "ISC — 矢量界面图标集"),
    ("image-rs", "MIT / Apache-2.0 — 图像编解码与缩略图"),
    ("serde / serde_json", "MIT / Apache-2.0 — 契约与设置序列化"),
    ("windows-rs", "MIT / Apache-2.0 — Windows 原生系统接口"),
    (
        "zip / flate2",
        "MIT / Apache-2.0 — ZIP 与 Deflate 工具包解包",
    ),
    ("sevenz-rust2", "Apache-2.0 — 纯 Rust 7z 压缩包解包"),
    ("sha2", "MIT / Apache-2.0 — 外部工具下载完整性校验"),
    ("smol", "Apache-2.0 / MIT — 轻量异步运行时与通道"),
    ("parse-video", "MIT — 短视频与图文链接解析引擎"),
];

#[derive(Debug, Clone)]
pub struct ToolDownloadState {
    pub percent: Option<f32>,
    pub stage: String,
    pub cancel: Arc<AtomicBool>,
}

pub struct SettingsPage {
    pub doc: SettingsDocument,
    pub active_section: SettingsSection,
    pub read_only_error: Option<String>,
    pub first_backup_path: Option<String>,
    pub has_parser_account: bool,
    pub parser_account_modal: Entity<ParserAccountModal>,
    pub thumb_cache: ParserThumbCacheUsage,
    pub tools: Vec<ToolRuntimeStatus>,
    pub tool_downloads: HashMap<String, ToolDownloadState>,
    pub is_scanning_tools: bool,
    pub is_checking_update: bool,
    pub update_result: Option<UpdateCheckResult>,
    pub can_rollback: bool,
    pub invalid_import_paths: Vec<InvalidPathItem>,
    pub mcp_status: McpConnectionStatus,
    pub credits_open: bool,
    pub font_restart_hint: bool,
    pub accent_error: Option<SharedString>,
    pub ingest_tpl_preview: Option<String>,
    pub ingest_tpl_error: Option<SharedString>,
    pub horiz_folder_error: Option<SharedString>,
    pub vert_folder_error: Option<SharedString>,

    // 受控输入与下拉实体（构造时创建，绝不在 render 创建）
    pub accent_input: Entity<InputState>,
    pub ingest_template_input: Entity<InputState>,
    pub horiz_folder_input: Entity<InputState>,
    pub vert_folder_input: Entity<InputState>,
    pub font_options: Vec<UiFontOption>,
    pub font_select: Entity<SelectState<SearchableVec<SharedString>>>,
    pub interval_select: Entity<SelectState<SearchableVec<SharedString>>>,
    pub scroll_handle: ScrollHandle,
    pub section_offsets: Rc<std::cell::RefCell<[f32; 7]>>,
    pub content_origin_y: Rc<std::cell::Cell<f32>>,

    /// 回填输入框/下拉框期间置 true，阻断反馈保存循环（GPUI_COOKBOOK §3.4）。
    syncing_inputs: bool,
    _subs: Vec<Subscription>,
    bg_tasks: Vec<Task<()>>,
    tool_tasks: HashMap<String, Task<()>>,
}

impl SettingsPage {
    pub fn new(window: &mut Window, cx: &mut Context<Self>) -> Self {
        let (doc, read_only_error, first_backup_path, fonts, has_account, thumb_cache) = {
            let state = cx.global::<AppState>();
            let doc = state.settings.snapshot();
            let ro = state.settings.read_only_error();
            let fb = state.settings.first_launch_backup_path();
            let fonts = state.platform.fonts.list_fonts();
            let acct = state.settings.has_saved_parser_account();
            let cache = state.settings.parser_thumb_cache_usage();
            (doc, ro, fb, fonts, acct, cache)
        };

        let accent_hex = doc.custom_accent_color();
        let accent_input = cx.new(|cx| {
            let mut s = InputState::new(window, cx).placeholder(ACCENT_PRESETS[0].hex);
            s.set_value(accent_hex, window, cx);
            s
        });
        let ingest_tpl = doc.ingest_template();
        let ingest_template_input = cx.new(|cx| {
            let mut s = InputState::new(window, cx).placeholder("{年份}{月份}\\{年份}{月份}{日期}");
            s.set_value(ingest_tpl, window, cx);
            s
        });
        let horiz_val = doc.horizontal_folder_name();
        let horiz_folder_input = cx.new(|cx| {
            let mut s = InputState::new(window, cx).placeholder("横版素材");
            s.set_value(horiz_val, window, cx);
            s
        });
        let vert_val = doc.vertical_folder_name();
        let vert_folder_input = cx.new(|cx| {
            let mut s = InputState::new(window, cx).placeholder("竖版素材");
            s.set_value(vert_val, window, cx);
            s
        });

        let mut font_options = vec![UiFontOption {
            canonical_name: String::new(),
            display_name: "跟随系统默认（Segoe UI Variable）".to_string(),
        }];
        font_options.extend(fonts);
        let font_labels: Vec<SharedString> = font_options
            .iter()
            .map(|f| SharedString::from(f.display_name.clone()))
            .collect();
        let cur_font = doc.ui_font_family();
        let font_idx = font_options
            .iter()
            .position(|f| f.canonical_name.eq_ignore_ascii_case(&cur_font))
            .unwrap_or(0);
        let font_select = cx.new(|cx| {
            SelectState::new(
                SearchableVec::new(font_labels),
                Some(IndexPath::new(font_idx)),
                window,
                cx,
            )
        });

        let interval_labels: Vec<SharedString> = INTERVAL_LABELS
            .iter()
            .map(|s| SharedString::from(*s))
            .collect();
        let cur_hours = doc.update_check_interval_hours();
        let interval_idx = INTERVAL_HOURS
            .iter()
            .position(|&h| h == cur_hours)
            .unwrap_or(1);
        let interval_select = cx.new(|cx| {
            SelectState::new(
                SearchableVec::new(interval_labels),
                Some(IndexPath::new(interval_idx)),
                window,
                cx,
            )
        });

        let mut subs = Vec::new();
        subs.push(
            cx.subscribe_in(&accent_input, window, |this, state, ev, _, cx| {
                if this.syncing_inputs {
                    return;
                }
                if matches!(
                    ev,
                    InputEvent::Change | InputEvent::Blur | InputEvent::PressEnter { .. }
                ) {
                    let raw = state.read(cx).value().to_string();
                    this.on_accent_hex_edited(raw, cx);
                }
            }),
        );
        subs.push(
            cx.subscribe_in(&ingest_template_input, window, |this, state, ev, _, cx| {
                if this.syncing_inputs {
                    return;
                }
                if matches!(
                    ev,
                    InputEvent::Change | InputEvent::Blur | InputEvent::PressEnter { .. }
                ) {
                    let val = state.read(cx).value().to_string();
                    this.on_ingest_template_edited(val, cx);
                }
            }),
        );
        subs.push(
            cx.subscribe_in(&horiz_folder_input, window, |this, state, ev, _, cx| {
                if this.syncing_inputs {
                    return;
                }
                if matches!(
                    ev,
                    InputEvent::Change | InputEvent::Blur | InputEvent::PressEnter { .. }
                ) {
                    let val = state.read(cx).value().to_string();
                    this.on_sorter_folder_edited(true, val, cx);
                }
            }),
        );
        subs.push(
            cx.subscribe_in(&vert_folder_input, window, |this, state, ev, _, cx| {
                if this.syncing_inputs {
                    return;
                }
                if matches!(
                    ev,
                    InputEvent::Change | InputEvent::Blur | InputEvent::PressEnter { .. }
                ) {
                    let val = state.read(cx).value().to_string();
                    this.on_sorter_folder_edited(false, val, cx);
                }
            }),
        );
        subs.push(
            cx.subscribe_in(&font_select, window, |this, state, ev, _, cx| {
                if this.syncing_inputs {
                    return;
                }
                if let SelectEvent::Confirm(_) = ev
                    && let Some(idx) = state.read(cx).selected_index(cx)
                    && let Some(opt) = this.font_options.get(idx.row).cloned()
                {
                    this.select_ui_font(opt.canonical_name, cx);
                }
            }),
        );
        subs.push(
            cx.subscribe_in(&interval_select, window, |this, state, ev, _, cx| {
                if this.syncing_inputs {
                    return;
                }
                if let SelectEvent::Confirm(_) = ev
                    && let Some(idx) = state.read(cx).selected_index(cx)
                    && let Some(&hours) = INTERVAL_HOURS.get(idx.row)
                {
                    this.update_doc_and_save(
                        move |d| d.set_update_check_interval_hours(hours),
                        false,
                        cx,
                    );
                }
            }),
        );

        let parser_account_modal = cx.new(|cx| ParserAccountModal::new(window, cx));
        subs.push(cx.observe(&parser_account_modal, |this, modal, cx| {
            let saved = modal.read(cx).saved_email.is_some();
            if this.has_parser_account != saved {
                this.has_parser_account = saved;
                cx.notify();
            }
        }));

        let mut page = Self {
            doc,
            active_section: SettingsSection::Update,
            read_only_error,
            first_backup_path,
            has_parser_account: has_account,
            parser_account_modal,
            thumb_cache,
            tools: Vec::new(),
            tool_downloads: HashMap::new(),
            is_scanning_tools: false,
            is_checking_update: false,
            update_result: None,
            can_rollback: false,
            invalid_import_paths: Vec::new(),
            mcp_status: McpConnectionStatus::Disabled,
            credits_open: false,
            font_restart_hint: false,
            accent_error: None,
            ingest_tpl_preview: None,
            ingest_tpl_error: None,
            horiz_folder_error: None,
            vert_folder_error: None,
            accent_input,
            ingest_template_input,
            horiz_folder_input,
            vert_folder_input,
            font_options,
            font_select,
            interval_select,
            scroll_handle: ScrollHandle::new(),
            section_offsets: Rc::new(std::cell::RefCell::new([0.0; 7])),
            content_origin_y: Rc::new(std::cell::Cell::new(0.0)),
            syncing_inputs: false,
            _subs: subs,
            bg_tasks: Vec::new(),
            tool_tasks: HashMap::new(),
        };
        page.refresh_dynamic_state(window, cx);
        page
    }

    pub fn select_section(&mut self, section: SettingsSection, cx: &mut Context<Self>) {
        self.active_section = section;
        let offset_y = self.section_offsets.borrow()[section.index()].max(0.0);
        self.scroll_handle.set_offset(point(px(0.0), px(-offset_y)));
        cx.notify();
    }

    pub fn refresh_dynamic_state(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let state = cx.global::<AppState>();
        let settings = state.settings.clone();
        let tools_svc = state.tools.clone();
        let paths = state.platform.paths.clone();
        let shell = state.platform.shell.clone();

        let doc = settings.snapshot();
        self.doc = doc.clone();
        self.read_only_error = settings.read_only_error();
        self.first_backup_path = settings.first_launch_backup_path();
        self.sync_controls_from_doc(window, cx);

        self.is_scanning_tools = true;
        cx.notify();

        let mcp_enabled = doc.ai_access_enabled();
        let ingest_root = doc.ingest_root();
        let ingest_tpl = doc.ingest_template();

        let task = cx.spawn(async move |this, cx| {
            let (tools, can_rb, cache, has_acct, mcp_st, tpl_res) = cx
                .background_spawn(async move {
                    let tools = tools_svc.probe_all(&doc);
                    let can_rb = settings.can_rollback();
                    let cache = settings.parser_thumb_cache_usage();
                    let has_acct = settings.has_saved_parser_account();
                    let mcp_st =
                        read_mcp_status(mcp_enabled, &paths.mcp_state_file(), shell.as_ref());
                    let tpl_res = settings.validate_ingest_template(&ingest_root, &ingest_tpl);
                    (tools, can_rb, cache, has_acct, mcp_st, tpl_res)
                })
                .await;

            let _ = this.update(cx, |page, cx| {
                page.is_scanning_tools = false;
                page.tools = tools;
                page.can_rollback = can_rb;
                page.thumb_cache = cache;
                page.has_parser_account = has_acct;
                page.mcp_status = mcp_st;
                match tpl_res {
                    Ok(preview) => {
                        page.ingest_tpl_preview = Some(preview);
                        page.ingest_tpl_error = None;
                    }
                    Err(err) => {
                        page.ingest_tpl_preview = None;
                        page.ingest_tpl_error = Some(err.into());
                    }
                }
                cx.notify();
            });
        });
        self.bg_tasks.push(task);
    }

    fn sync_controls_from_doc(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        self.syncing_inputs = true;
        let accent = self.doc.custom_accent_color();
        self.accent_input.update(cx, |s, cx| {
            if s.value().as_ref() != accent {
                s.set_value(accent, window, cx);
            }
        });
        let tpl = self.doc.ingest_template();
        self.ingest_template_input.update(cx, |s, cx| {
            if s.value().as_ref() != tpl {
                s.set_value(tpl, window, cx);
            }
        });
        let horiz = self.doc.horizontal_folder_name();
        self.horiz_folder_input.update(cx, |s, cx| {
            if s.value().as_ref() != horiz {
                s.set_value(horiz, window, cx);
            }
        });
        let vert = self.doc.vertical_folder_name();
        self.vert_folder_input.update(cx, |s, cx| {
            if s.value().as_ref() != vert {
                s.set_value(vert, window, cx);
            }
        });
        let cur_font = self.doc.ui_font_family();
        if let Some(ix) = self
            .font_options
            .iter()
            .position(|f| f.canonical_name.eq_ignore_ascii_case(&cur_font))
        {
            self.font_select.update(cx, |s, cx| {
                s.set_selected_index(Some(IndexPath::new(ix)), window, cx);
            });
        }
        let cur_h = self.doc.update_check_interval_hours();
        if let Some(ix) = INTERVAL_HOURS.iter().position(|&h| h == cur_h) {
            self.interval_select.update(cx, |s, cx| {
                s.set_selected_index(Some(IndexPath::new(ix)), window, cx);
            });
        }
        self.syncing_inputs = false;
    }

    pub fn update_doc_and_save(
        &mut self,
        mutate: impl FnOnce(&mut SettingsDocument),
        refresh_appearance: bool,
        cx: &mut Context<Self>,
    ) {
        if let Some(ro) = &self.read_only_error {
            AppState::toast(
                ToastSpec::new(format!("当前设置处于只读保护：{ro}"), ToastSeverity::Error),
                cx,
            );
            return;
        }
        let previous = self.doc.clone();
        let mut candidate = self.doc.clone();
        mutate(&mut candidate);
        self.doc = candidate.clone();
        if refresh_appearance {
            AppState::sync_from_settings(&candidate, cx);
        }
        cx.notify();

        let settings = cx.global::<AppState>().settings.clone();
        let task = cx.spawn(async move |this, cx| {
            let res = cx
                .background_spawn(async move { settings.commit(candidate) })
                .await;
            let _ = this.update(cx, |page, cx| match res {
                Ok(saved) => {
                    page.doc = saved.clone();
                    if refresh_appearance {
                        AppState::sync_from_settings(&saved, cx);
                    }
                    cx.notify();
                }
                Err(err) => {
                    // 写入失败回滚界面状态并提示用户
                    page.doc = previous.clone();
                    if refresh_appearance {
                        AppState::sync_from_settings(&previous, cx);
                    }
                    AppState::toast(
                        ToastSpec::new(format!("保存设置失败：{err}"), ToastSeverity::Error),
                        cx,
                    );
                    cx.notify();
                }
            });
        });
        self.bg_tasks.push(task);
    }

    pub fn set_theme_mode(&mut self, mode: &'static str, cx: &mut Context<Self>) {
        self.update_doc_and_save(move |d| d.set_theme_mode(mode), true, cx);
    }

    pub fn set_follow_accent(&mut self, follow: bool, cx: &mut Context<Self>) {
        self.update_doc_and_save(move |d| d.set_follow_accent_color(follow), true, cx);
    }

    pub fn pick_accent_preset(
        &mut self,
        hex: SharedString,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        self.accent_error = None;
        self.syncing_inputs = true;
        self.accent_input
            .update(cx, |s, cx| s.set_value(hex.clone(), window, cx));
        self.syncing_inputs = false;
        let hex_str = hex.to_string();
        self.update_doc_and_save(
            move |d| {
                d.set_follow_accent_color(false);
                d.set_custom_accent_color(&hex_str);
            },
            true,
            cx,
        );
    }

    fn on_accent_hex_edited(&mut self, raw: String, cx: &mut Context<Self>) {
        if parse_hex_rgb(&raw).is_none() {
            self.accent_error =
                Some(format!("请输入 6 位十六进制颜色，例如 {}", ACCENT_PRESETS[0].hex).into());
            cx.notify();
            return;
        }
        self.accent_error = None;
        let normalized = if raw.trim().starts_with('#') {
            raw.trim().to_ascii_uppercase()
        } else {
            format!("#{}", raw.trim().to_ascii_uppercase())
        };
        self.update_doc_and_save(
            move |d| {
                d.set_follow_accent_color(false);
                d.set_custom_accent_color(&normalized);
            },
            true,
            cx,
        );
    }

    fn select_ui_font(&mut self, family: String, cx: &mut Context<Self>) {
        self.font_restart_hint = true;
        self.update_doc_and_save(move |d| d.set_ui_font_family(&family), true, cx);
    }

    pub fn toggle_start_with_windows(&mut self, enabled: bool, cx: &mut Context<Self>) {
        let settings = cx.global::<AppState>().settings.clone();
        let previous = self.doc.start_with_windows();
        self.doc.set_start_with_windows(enabled);
        cx.notify();

        let task = cx.spawn(async move |this, cx| {
            let sync_res = cx
                .background_spawn(async move {
                    settings.sync_startup_task(enabled)?;
                    let mut doc = settings.snapshot();
                    doc.set_start_with_windows(enabled);
                    settings.commit(doc)
                })
                .await;
            let _ = this.update(cx, |page, cx| match sync_res {
                Ok(saved) => {
                    page.doc = saved;
                    AppState::toast(
                        ToastSpec::new(
                            if enabled {
                                "已注册 Windows 开机自启计划任务"
                            } else {
                                "已停用开机自启计划任务"
                            },
                            ToastSeverity::Success,
                        ),
                        cx,
                    );
                    cx.notify();
                }
                Err(err) => {
                    page.doc.set_start_with_windows(previous);
                    AppState::toast(
                        ToastSpec::new(format!("更新开机自启失败：{err}"), ToastSeverity::Error),
                        cx,
                    );
                    cx.notify();
                }
            });
        });
        self.bg_tasks.push(task);
    }

    pub fn check_updates_now(&mut self, cx: &mut Context<Self>) {
        if self.is_checking_update {
            return;
        }
        self.is_checking_update = true;
        cx.notify();

        let tools = cx.global::<AppState>().tools.clone();
        let channel = self.doc.update_channel();
        let skipped = self.doc.skipped_version();
        let task = cx.spawn(async move |this, cx| {
            let res = cx
                .background_spawn(async move {
                    tools.check_app_update(
                        APP_VERSION,
                        &channel,
                        if skipped.is_empty() {
                            None
                        } else {
                            Some(skipped.as_str())
                        },
                    )
                })
                .await;
            let _ = this.update(cx, |page, cx| {
                page.is_checking_update = false;
                let sev = match res.state {
                    UpdateCheckState::Available => ToastSeverity::Info,
                    UpdateCheckState::UpToDate => ToastSeverity::Success,
                    UpdateCheckState::Error => ToastSeverity::Error,
                };
                AppState::toast(ToastSpec::new(res.message.clone(), sev), cx);
                page.update_result = Some(res);
                cx.notify();
            });
        });
        self.bg_tasks.push(task);
    }

    pub fn open_update_download(&self, cx: &mut Context<Self>) {
        if let Some(res) = &self.update_result
            && let Some(url) = &res.download_uri
        {
            let _ = cx.global::<AppState>().platform.shell.open_url(url);
        }
    }

    pub fn skip_latest_version(&mut self, cx: &mut Context<Self>) {
        if let Some(ver) = self
            .update_result
            .as_ref()
            .and_then(|r| r.latest_version.clone())
        {
            self.update_doc_and_save(move |d| d.set_skipped_version(&ver), false, cx);
            AppState::toast(
                ToastSpec::new("已跳过当前提示版本", ToastSeverity::Info),
                cx,
            );
        }
    }

    pub fn pick_tool_file(&mut self, tool_id: String, window: &mut Window, cx: &mut Context<Self>) {
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        let settings = cx.global::<AppState>().settings.clone();
        let tools_svc = cx.global::<AppState>().tools.clone();
        let filters = vec![FileFilter::new("外部工具文件", "*.exe;*.dll;*.onnx;*.*")];
        let task = cx.spawn_in(window, async move |this, cx| {
            let picked = cx
                .background_executor()
                .spawn(async move {
                    let files = dialogs.pick_files("选择外部工具文件", &filters, false);
                    let Some(first) = files.into_iter().next() else {
                        return Ok(None);
                    };
                    let path_str = first.to_string_lossy().into_owned();
                    let status = tools_svc.probe_one(&tool_id, &path_str);
                    if !status.ready {
                        return Err("所选文件不存在或无法通过工具校验。".to_string());
                    }
                    let mut doc = settings.snapshot();
                    doc.set_tool_path(
                        &tool_id,
                        status.path.as_deref().unwrap_or(&path_str),
                        status.detected_version.as_deref().unwrap_or(""),
                    );
                    let saved = settings.commit(doc)?;
                    let all = tools_svc.probe_all(&saved);
                    Ok(Some((saved, all)))
                })
                .await;
            let _ = this.update(cx, |page, cx| match picked {
                Ok(Some((saved, all))) => {
                    page.doc = saved;
                    page.tools = all;
                    AppState::toast(ToastSpec::new("已更新工具路径", ToastSeverity::Success), cx);
                    cx.notify();
                }
                Ok(None) => {}
                Err(err) => {
                    AppState::toast(ToastSpec::new(err, ToastSeverity::Error), cx);
                }
            });
        });
        self.bg_tasks.push(task);
    }

    pub fn download_tool(&mut self, tool_id: String, cx: &mut Context<Self>) {
        if self.tool_downloads.contains_key(&tool_id) {
            return;
        }
        let hub = cx.global::<AppState>().task_hub.clone();
        let display = self
            .tools
            .iter()
            .find(|t| t.def.id == tool_id)
            .map(|t| t.def.display_name.clone())
            .unwrap_or_else(|| tool_id.clone());
        let task_handle = match hub.begin(PageId::Settings, format!("下载 {display}"), true) {
            Ok(h) => h,
            Err(e) => {
                AppState::toast(
                    ToastSpec::new(format!("无法启动下载：{e}"), ToastSeverity::Warning),
                    cx,
                );
                return;
            }
        };
        let cancel_flag = Arc::new(AtomicBool::new(false));
        let shutdown = task_handle.shutdown();

        self.tool_downloads.insert(
            tool_id.clone(),
            ToolDownloadState {
                percent: None,
                stage: "准备下载…".into(),
                cancel: cancel_flag.clone(),
            },
        );
        cx.notify();

        let tools_svc = cx.global::<AppState>().tools.clone();
        let settings = cx.global::<AppState>().settings.clone();
        let (tx, rx) = smol::channel::unbounded::<(Option<f32>, String)>();
        let tid_bg = tool_id.clone();
        let cancel_bg = cancel_flag.clone();

        let work = cx.background_spawn(async move {
            let installed = tools_svc.download_and_install(
                &tid_bg,
                &move |got, total, stage| {
                    let pct = total
                        .filter(|&t| t > 0)
                        .map(|t| ((got as f64 / t as f64) * 100.0).clamp(0.0, 100.0) as f32);
                    let _ = tx.try_send((pct, stage.to_string()));
                },
                &move || cancel_bg.load(Ordering::Relaxed) || shutdown.is_cancelled(),
            )?;
            let status = tools_svc.probe_one(&tid_bg, &installed);
            let mut doc = settings.snapshot();
            doc.set_tool_path(
                &tid_bg,
                &installed,
                status
                    .detected_version
                    .as_deref()
                    .unwrap_or(&status.def.version),
            );
            let saved = settings.commit(doc)?;
            let all = tools_svc.probe_all(&saved);
            Ok::<(SettingsDocument, Vec<ToolRuntimeStatus>), String>((saved, all))
        });

        let tid_ui = tool_id.clone();
        let task = cx.spawn(async move |this, cx| {
            while let Ok((mut pct, mut stage)) = rx.recv().await {
                while let Ok((np, ns)) = rx.try_recv() {
                    pct = np;
                    stage = ns;
                }
                task_handle.report(pct.map(f64::from), format!("{display}：{stage}"));
                let keep = this.update(cx, |page, cx| {
                    if let Some(st) = page.tool_downloads.get_mut(&tid_ui) {
                        st.percent = pct;
                        st.stage = stage;
                        cx.notify();
                    }
                });
                if keep.is_err() {
                    break;
                }
            }
            let result = work.await;
            drop(task_handle);
            let _ = this.update(cx, |page, cx| {
                page.tool_downloads.remove(&tid_ui);
                page.tool_tasks.remove(&tid_ui);
                match result {
                    Ok((saved, all)) => {
                        page.doc = saved;
                        page.tools = all;
                        AppState::toast(
                            ToastSpec::new(format!("{display} 安装完成"), ToastSeverity::Success),
                            cx,
                        );
                    }
                    Err(err) => {
                        AppState::toast(
                            ToastSpec::new(
                                format!("{display} 安装失败：{err}"),
                                ToastSeverity::Error,
                            ),
                            cx,
                        );
                    }
                }
                cx.notify();
            });
        });
        self.tool_tasks.insert(tool_id, task);
    }

    pub fn cancel_tool_download(&mut self, tool_id: &str, cx: &mut Context<Self>) {
        if let Some(st) = self.tool_downloads.get_mut(tool_id) {
            st.cancel.store(true, Ordering::Relaxed);
            st.stage = "正在取消…".into();
            cx.notify();
        }
    }

    pub fn open_tool_location(&self, path: &str, cx: &mut Context<Self>) {
        let _ = cx
            .global::<AppState>()
            .platform
            .shell
            .reveal_file(Path::new(path));
    }

    pub fn open_url(&self, url: &str, cx: &mut Context<Self>) {
        let _ = cx.global::<AppState>().platform.shell.open_url(url);
    }

    pub fn pick_workspace_dir(
        &mut self,
        title: &'static str,
        apply: impl Fn(&mut SettingsDocument, &str) + Send + Sync + 'static,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        let task = cx.spawn_in(window, async move |this, cx| {
            let picked = cx
                .background_executor()
                .spawn(async move { dialogs.pick_folder(title) })
                .await;
            if let Some(dir) = picked {
                let s = dir.to_string_lossy().into_owned();
                let _ = this.update(cx, |page, cx| {
                    page.update_doc_and_save(move |d| apply(d, &s), false, cx);
                });
            }
        });
        self.bg_tasks.push(task);
    }

    fn on_ingest_template_edited(&mut self, val: String, cx: &mut Context<Self>) {
        let settings = cx.global::<AppState>().settings.clone();
        let root = self.doc.ingest_root();
        let val_bg = val.clone();
        let task = cx.spawn(async move |this, cx| {
            let check = cx
                .background_spawn(async move { settings.validate_ingest_template(&root, &val_bg) })
                .await;
            let _ = this.update(cx, |page, cx| match check {
                Ok(preview) => {
                    page.ingest_tpl_preview = Some(preview);
                    page.ingest_tpl_error = None;
                    page.update_doc_and_save(move |d| d.set_ingest_template(&val), false, cx);
                }
                Err(err) => {
                    page.ingest_tpl_preview = None;
                    page.ingest_tpl_error = Some(err.into());
                    cx.notify();
                }
            });
        });
        self.bg_tasks.push(task);
    }

    fn on_sorter_folder_edited(&mut self, horizontal: bool, val: String, cx: &mut Context<Self>) {
        let settings = cx.global::<AppState>().settings.clone();
        let val_bg = val.clone();
        let task = cx.spawn(async move |this, cx| {
            let check = cx
                .background_spawn(async move { settings.validate_folder_name(&val_bg) })
                .await;
            let _ = this.update(cx, |page, cx| match check {
                Ok(norm) => {
                    if horizontal {
                        page.horiz_folder_error = None;
                        page.update_doc_and_save(
                            move |d| d.set_horizontal_folder_name(&norm),
                            false,
                            cx,
                        );
                    } else {
                        page.vert_folder_error = None;
                        page.update_doc_and_save(
                            move |d| d.set_vertical_folder_name(&norm),
                            false,
                            cx,
                        );
                    }
                }
                Err(err) => {
                    if horizontal {
                        page.horiz_folder_error = Some(err.into());
                    } else {
                        page.vert_folder_error = Some(err.into());
                    }
                    cx.notify();
                }
            });
        });
        self.bg_tasks.push(task);
    }

    pub fn clear_parser_thumb_cache(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let entity = cx.entity().clone();
        let files = self.thumb_cache.file_count;
        confirm(
            ConfirmSpec {
                title: "清理媒体解析缩略图缓存".into(),
                consequence: format!(
                    "将删除 {files} 个缩略图缓存文件，不影响原始下载素材与收藏记录。"
                )
                .into(),
                confirm: "清理缓存".into(),
                cancel: "取消".into(),
                danger: false,
                on_confirm: Rc::new(move |_, cx| {
                    let settings = cx.global::<AppState>().settings.clone();
                    let ent = entity.clone();
                    cx.spawn(async move |cx| {
                        let (del, freed, failed) = cx
                            .background_spawn(async move { settings.clear_parser_thumb_cache() })
                            .await;
                        cx.update(|cx| {
                            ent.update(cx, |page, cx| {
                                page.thumb_cache =
                                    cx.global::<AppState>().settings.parser_thumb_cache_usage();
                                let mb = freed as f64 / (1024.0 * 1024.0);
                                let msg = if failed == 0 {
                                    format!("已清理 {del} 个缓存文件（释放 {mb:.1} MB）")
                                } else {
                                    format!("已清理 {del} 个文件，{failed} 个占用中未删")
                                };
                                AppState::toast(ToastSpec::new(msg, ToastSeverity::Success), cx);
                                cx.notify();
                            });
                        });
                    })
                    .detach();
                }),
            },
            window,
            cx,
        );
    }

    pub fn manage_parser_account(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let modal = self.parser_account_modal.clone();
        modal.update(cx, |m, cx| m.open(window, cx));
        cx.notify();
    }

    pub fn export_backup(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        let settings = cx.global::<AppState>().settings.clone();
        let filters = vec![FileFilter::new("MediaTools 配置备份 (*.json)", "*.json")];
        let task = cx.spawn_in(window, async move |_, cx| {
            let res = cx
                .background_executor()
                .spawn(async move {
                    let Some(dest) = dialogs.save_file(
                        "导出 MediaTools 配置备份",
                        "mediatools-backup.json",
                        &filters,
                    ) else {
                        return Ok(None);
                    };
                    settings.export_backup(&dest, APP_VERSION).map(Some)
                })
                .await;
            let _ = cx.update(|_, cx| match res {
                Ok(Some(sum)) => {
                    let msg = if sum.contains_credentials {
                        format!("已导出备份（含登录凭证，请勿外发）：{}", sum.output_path)
                    } else {
                        format!("已导出备份：{}", sum.output_path)
                    };
                    AppState::toast(ToastSpec::new(msg, ToastSeverity::Success), cx);
                }
                Ok(None) => {}
                Err(err) => {
                    AppState::toast(
                        ToastSpec::new(format!("导出备份失败：{err}"), ToastSeverity::Error),
                        cx,
                    );
                }
            });
        });
        self.bg_tasks.push(task);
    }

    pub fn import_backup(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        let settings = cx.global::<AppState>().settings.clone();
        let filters = vec![FileFilter::new("MediaTools 配置备份 (*.json)", "*.json")];
        let task = cx.spawn_in(window, async move |this, cx| {
            let preview_res = cx
                .background_executor()
                .spawn(async move {
                    let files = dialogs.pick_files("选择配置备份文件", &filters, false);
                    let Some(src) = files.into_iter().next() else {
                        return Ok(None);
                    };
                    settings.prepare_import(&src).map(Some)
                })
                .await;
            let _ = this.update_in(cx, |_page, window, cx| match preview_res {
                Ok(Some(preview)) => {
                    let ent = cx.entity().clone();
                    let warn_text = preview
                        .warning
                        .as_deref()
                        .unwrap_or("导入前会自动留存当前配置快照，导入后可一键回滚。");
                    let consequence = format!(
                        "备份类型：{}（{}）。{}",
                        preview.kind, preview.source_format, warn_text
                    );
                    confirm(
                        ConfirmSpec {
                            title: "确认导入配置备份".into(),
                            consequence: consequence.into(),
                            confirm: "覆盖并导入".into(),
                            cancel: "取消".into(),
                            danger: false,
                            on_confirm: Rc::new(move |window, cx| {
                                ent.update(cx, |p, cx| {
                                    p.apply_backup_preview(preview.clone(), window, cx);
                                });
                            }),
                        },
                        window,
                        cx,
                    );
                }
                Ok(None) => {}
                Err(err) => {
                    AppState::toast(
                        ToastSpec::new(format!("校验备份文件失败：{err}"), ToastSeverity::Error),
                        cx,
                    );
                }
            });
            let _ = &this;
        });
        self.bg_tasks.push(task);
    }

    fn apply_backup_preview(
        &mut self,
        preview: mt_services::BackupImportPreview,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let settings = cx.global::<AppState>().settings.clone();
        let task = cx.spawn_in(window, async move |this, cx| {
            let res = cx
                .background_executor()
                .spawn(async move { settings.apply_import(&preview) })
                .await;
            let _ = this.update_in(cx, |page, window, cx| match res {
                Ok((reloaded, invalid)) => {
                    page.doc = reloaded.clone();
                    page.invalid_import_paths = invalid;
                    AppState::sync_from_settings(&reloaded, cx);
                    page.refresh_dynamic_state(window, cx);
                    AppState::toast(
                        ToastSpec::new("配置备份已导入并生效", ToastSeverity::Success),
                        cx,
                    );
                }
                Err(err) => {
                    AppState::toast(
                        ToastSpec::new(format!("导入配置失败：{err}"), ToastSeverity::Error),
                        cx,
                    );
                }
            });
        });
        self.bg_tasks.push(task);
    }

    pub fn rollback_import(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if !self.can_rollback {
            return;
        }
        let ent = cx.entity().clone();
        confirm(
            ConfirmSpec {
                title: "回滚上次配置导入".into(),
                consequence: "将恢复最近一次导入前自动备份的设置文件，当前改动会被替换。".into(),
                confirm: "确认回滚".into(),
                cancel: "取消".into(),
                danger: true,
                on_confirm: Rc::new(move |window, cx| {
                    let settings = cx.global::<AppState>().settings.clone();
                    let ent = ent.clone();
                    ent.update(cx, |page, cx| {
                        let task = cx.spawn_in(window, async move |this, cx| {
                            let res = cx
                                .background_executor()
                                .spawn(async move { settings.rollback_last_import() })
                                .await;
                            let _ = this.update_in(cx, |page, window, cx| match res {
                                Ok((reloaded, sum)) => {
                                    page.doc = reloaded.clone();
                                    page.invalid_import_paths.clear();
                                    AppState::sync_from_settings(&reloaded, cx);
                                    page.refresh_dynamic_state(window, cx);
                                    AppState::toast(
                                        ToastSpec::new(
                                            format!("已回滚 {} 个配置文件", sum.restored_files),
                                            ToastSeverity::Success,
                                        ),
                                        cx,
                                    );
                                }
                                Err(err) => {
                                    AppState::toast(
                                        ToastSpec::new(
                                            format!("回滚失败：{err}"),
                                            ToastSeverity::Error,
                                        ),
                                        cx,
                                    );
                                }
                            });
                        });
                        page.bg_tasks.push(task);
                    });
                }),
            },
            window,
            cx,
        );
    }

    pub fn refresh_mcp_status(&mut self, cx: &mut Context<Self>) {
        let state = cx.global::<AppState>();
        self.mcp_status = read_mcp_status(
            self.doc.ai_access_enabled(),
            &state.platform.paths.mcp_state_file(),
            state.platform.shell.as_ref(),
        );
        cx.notify();
    }

    fn current_exe_string() -> String {
        std::env::current_exe()
            .unwrap_or_else(|_| PathBuf::from("MediaTools.WinUI.exe"))
            .to_string_lossy()
            .into_owned()
    }

    pub fn copy_mcp_snippet(&self, kind: &'static str, cx: &mut Context<Self>) {
        let exe = Self::current_exe_string();
        let (text, label) = match kind {
            "prompt" => (build_ai_setup_prompt(&exe), "AI 配置提示词"),
            "json" => (build_mcp_json_config(&exe), "MCP JSON 配置"),
            _ => (build_mcp_cli_commands(&exe), "MCP CLI 注册命令"),
        };
        cx.write_to_clipboard(ClipboardItem::new_string(text));
        AppState::toast(
            ToastSpec::new(format!("已复制 {label} 到剪贴板"), ToastSeverity::Success),
            cx,
        );
    }

    pub fn export_mcp_skill(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let dialogs = cx.global::<AppState>().platform.dialogs.clone();
        let content = build_skill_markdown(&Self::current_exe_string());
        let filters = vec![FileFilter::new("Markdown 文档 (*.md)", "*.md")];
        let task = cx.spawn_in(window, async move |_, cx| {
            let res = cx
                .background_executor()
                .spawn(async move {
                    let Some(dest) =
                        dialogs.save_file("导出 MediaTools MCP SKILL.md", "SKILL.md", &filters)
                    else {
                        return Ok(None);
                    };
                    std::fs::write(&dest, content)
                        .map_err(|e| format!("写入 SKILL.md 失败：{e}"))?;
                    Ok::<Option<PathBuf>, String>(Some(dest))
                })
                .await;
            let _ = cx.update(|_, cx| match res {
                Ok(Some(p)) => AppState::toast(
                    ToastSpec::new(
                        format!("已导出 SKILL.md：{}", p.display()),
                        ToastSeverity::Success,
                    ),
                    cx,
                ),
                Ok(None) => {}
                Err(e) => AppState::toast(ToastSpec::new(e, ToastSeverity::Error), cx),
            });
        });
        self.bg_tasks.push(task);
    }

    pub fn open_config_dir(&self, cx: &mut Context<Self>) {
        let dir = cx.global::<AppState>().platform.paths.config_dir();
        let _ = cx.global::<AppState>().platform.shell.open_folder(&dir);
    }

    pub fn open_logs_dir(&self, cx: &mut Context<Self>) {
        let dir = cx.global::<AppState>().platform.paths.logs_dir();
        let _ = std::fs::create_dir_all(&dir);
        let _ = cx.global::<AppState>().platform.shell.open_folder(&dir);
    }
}

impl StudioPage for SettingsPage {
    fn on_enter(&mut self, param: Option<NavParam>, window: &mut Window, cx: &mut Context<Self>) {
        if let Some(NavParam::Section(sec)) = param
            && let Some(parsed) = SettingsSection::from_key(sec.as_ref())
        {
            self.select_section(parsed, cx);
        }
        self.refresh_dynamic_state(window, cx);
    }

    fn on_leave(&mut self, _cx: &mut Context<Self>) {}

    fn blocks_shell_shortcuts(&self, cx: &gpui_kit::App) -> bool {
        self.parser_account_modal.read(cx).open
    }
}
