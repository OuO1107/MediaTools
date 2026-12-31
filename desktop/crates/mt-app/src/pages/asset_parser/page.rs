//! 媒体解析页状态与业务逻辑（`AssetParserPage`）。
//!
//! 双解析源（`parse-video` 本地 CLI 与 `flyparse` 云端 HTTP API）严格按用户当前选择执行，
//! 任何错误都不会静默切换解析源；账号凭据统一走 `AssetParserService` 的 DPAPI 加密存储。

use crate::app_state::AppState;
use crate::pages::asset_parser::account::ParserAccountModal;
use crate::pages::{NavParam, PageId, StudioPage};
use crate::shell::toast::{ToastSeverity, ToastSpec};
use gpui_kit::{
    App, AppContext as _, Context, Entity, FocusHandle, Focusable, RenderImage, Subscription, Task,
    Window,
};
use mt_backend::CancelToken;
use mt_contract::parser::{ParserMediaItem, ParserParseResponse};
use mt_services::{AssetParserService, ParserHistoryEntry, ParserLocalStoreData};
use mt_ui::{InputEvent, InputState, NoticeSeverity};
use serde::Deserialize;
use std::collections::{HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

/// 解析源常量：本地免账号 CLI。
pub const SOURCE_PARSE_VIDEO: &str = "parse-video";
/// 解析源常量：飞解析云端 API。
pub const SOURCE_FLYPARSE: &str = "flyparse";
/// 下载模式：先预览后手动下载。
pub const MODE_MANUAL: &str = "manual";
/// 下载模式：解析后按勾选类型自动下载。
pub const MODE_AUTOMATIC: &str = "automatic";

/// 支持平台提示（本地 parse-video）。
pub const PARSE_VIDEO_PLATFORMS_SHORT: &str = "parse-video（本地免账号）：抖音 · 小红书 · B站 · 快手 · 微博 · 西瓜等 20+ 平台（不支持微信视频号，请切换 flyparse）";
pub const PARSE_VIDEO_PLATFORMS_TOOLTIP: &str = "parse-video 本地引擎（wujunwei928/parse-video，MIT，免账号）：支持抖音、快手、小红书、B站、微博、皮皮虾、火山、微视、西瓜、好看、皮皮搞笑、最右、梨视频、虎牙、AcFun、腾讯视频、搜狐、央视网、X/Twitter 等；不支持微信视频号，如需解析视频号请手动切换为 flyparse。";
/// 支持平台提示（飞解析）。
pub const FLYPARSE_PLATFORMS_SHORT: &str =
    "flyparse（需自备账号）：抖音 · 微信视频号 · 小红书 · B站 · 快手等";
pub const FLYPARSE_PLATFORMS_TOOLTIP: &str = "flyparse 解析通道（parse.flyinglife.cn）：需在「账号管理」或「设置」填写自己的账号；支持抖音、微信视频号、小红书、B站、快手、微博、YouTube、TikTok、Instagram 等。";

/// 结果类型筛选。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ParserFilter {
    All,
    Images,
    Videos,
    Audio,
}

impl ParserFilter {
    /// 对应的媒体类型中文名（`All` 无匹配类型）。
    pub const fn media_type(self) -> Option<&'static str> {
        match self {
            Self::All => None,
            Self::Images => Some("图片"),
            Self::Videos => Some("视频"),
            Self::Audio => Some("音频"),
        }
    }
}

/// 同组素材（同一 `group_key` 收集多档清晰度变体）。
#[derive(Debug, Clone)]
pub struct ParserMediaGroup {
    pub key: String,
    pub display_name: String,
    pub media_type: String,
    pub variants: Vec<ParserMediaItem>,
}

/// 单条下载状态。
#[derive(Debug, Clone)]
pub struct DownloadState {
    pub progress: Option<f32>,
    pub status: String,
    pub error: Option<String>,
    pub is_active: bool,
    pub is_done: bool,
    pub is_cancelled: bool,
    pub token: CancelToken,
}

impl DownloadState {
    fn queued(token: CancelToken) -> Self {
        Self {
            progress: Some(0.0),
            status: "准备下载…".to_string(),
            error: None,
            is_active: true,
            is_done: false,
            is_cancelled: false,
            token,
        }
    }
}

enum DownloadWorkerMsg {
    Progress { done: u64, total: Option<u64> },
    Done(Result<String, String>),
}

struct SharedDownloadProgress {
    done: u64,
    total: Option<u64>,
}

/// 媒体解析页主体。
pub struct AssetParserPage {
    pub focus_handle: FocusHandle,
    /// 链接/分享文本输入框。
    pub links_input: Entity<InputState>,
    /// 输入框是否聚焦（用于 `blocks_shell_shortcuts`）。
    pub links_focused: bool,
    /// 飞解析账号管理弹窗。
    pub account_modal: Entity<ParserAccountModal>,
    pub account_modal_was_open: bool,

    pub parse_source: String,
    pub download_mode: String,
    pub auto_audio: bool,
    pub auto_video: bool,
    pub auto_image: bool,
    pub auto_text: bool,
    pub open_folder_after_download: bool,
    pub download_directory: String,

    pub is_parsing: bool,
    pub parse_stage: String,
    parse_generation: u64,
    parse_cancel: Option<CancelToken>,
    pub parse_task: Option<Task<()>>,

    pub error_banner: Option<(NoticeSeverity, String, String)>,
    pub account_banner: Option<(NoticeSeverity, String, String)>,
    pub has_saved_account: bool,

    pub current_entry: Option<ParserHistoryEntry>,
    pub results: Vec<ParserMediaItem>,
    pub result_title: String,
    pub result_summary: String,
    pub result_text: String,
    pub result_additional_info: String,
    pub result_used_image_fallback: bool,
    pub result_fallback_reason: String,
    pub active_filter: ParserFilter,
    pub selected_group_keys: HashSet<String>,
    pub selected_quality: HashMap<String, usize>,
    pub downloads: HashMap<String, DownloadState>,

    pub history: Vec<ParserHistoryEntry>,
    pub local_data: ParserLocalStoreData,
    /// WinUI 历史记录兼容解析出的封面 URL（按历史条目 id）。
    pub history_cover_urls: HashMap<String, String>,

    pub thumbnails: HashMap<String, Arc<RenderImage>>,
    pub thumbnail_sizes: HashMap<String, (u32, u32)>,
    pub requested_thumbnails: HashSet<String>,
    pub failed_thumbnails: HashSet<String>,

    pub parse_video_path: Option<PathBuf>,
    _subs: Vec<Subscription>,
    background_tasks: Vec<Task<()>>,
}

impl AssetParserPage {
    pub fn new(window: &mut Window, cx: &mut Context<Self>) -> Self {
        let (parser, initial_parse_video) = {
            let state = cx.global::<AppState>();
            let configured = state.settings.snapshot().tool_path("parse-video");
            let probed = state.tools.probe_one("parse-video", &configured);
            let dirs = state.platform.paths.clone();
            (
                state.parser.clone(),
                probed.path.map(PathBuf::from).or_else(|| {
                    let cand = dirs.dependencies_folder.join("parse-video.exe");
                    cand.is_file().then_some(cand)
                }),
            )
        };
        let history_compat = {
            let paths = cx
                .global::<AppState>()
                .platform
                .paths
                .parser_history_candidates();
            read_history_compat(&paths)
        };
        let mut local_data = parser.load_local_store();
        merge_history_compat(&mut local_data.history, &history_compat);
        let mut history_cover_urls = HashMap::new();
        for entry in &local_data.history {
            let cover = cover_url_for_entry(entry, history_compat.get(entry.id.trim()));
            if !cover.is_empty() {
                history_cover_urls.insert(entry.id.clone(), cover);
            }
        }
        let options = local_data.options.clone();
        let parse_source = parser.normalize_source(&options.parse_source);
        let download_mode = normalize_download_mode(&options.download_mode);
        let history: Vec<ParserHistoryEntry> = sorted_history(local_data.history.clone());
        let has_saved_account = parser.load_credentials().is_some();
        let links_input =
            cx.new(|cx| InputState::new(window, cx).placeholder("粘贴链接或分享文本，每行一条"));
        let mut subs = Vec::new();
        subs.push(
            cx.subscribe_in(&links_input, window, |this, _, ev, _, cx| match ev {
                InputEvent::Focus => {
                    this.links_focused = true;
                    cx.notify();
                }
                InputEvent::Blur => {
                    this.links_focused = false;
                    cx.notify();
                }
                _ => {}
            }),
        );
        let account_modal = cx.new(|cx| ParserAccountModal::new(window, cx));
        subs.push(cx.observe(&account_modal, |this, modal, cx| {
            let (open, saved) = {
                let m = modal.read(cx);
                (m.open, m.saved_email.is_some())
            };
            let closed = this.account_modal_was_open && !open;
            this.account_modal_was_open = open;
            if saved != this.has_saved_account {
                this.has_saved_account = saved;
                if saved {
                    this.account_banner = Some((
                        NoticeSeverity::Success,
                        "账号已就绪".to_string(),
                        "账号已加密保存在本机，后续解析会自动复用。".to_string(),
                    ));
                }
                cx.notify();
            } else if closed {
                cx.notify();
            }
            if !saved {
                this.has_saved_account =
                    cx.global::<AppState>().parser.load_credentials().is_some();
            }
        }));
        let focus_handle = cx.focus_handle();
        Self {
            focus_handle,
            links_input,
            links_focused: false,
            account_modal,
            account_modal_was_open: false,
            parse_source,

            download_mode,
            auto_audio: options.auto_download_audio,
            auto_video: options.auto_download_video,
            auto_image: options.auto_download_image,
            auto_text: options.auto_download_text,
            open_folder_after_download: options.open_folder_after_download,
            download_directory: options.download_directory.clone(),
            is_parsing: false,
            parse_stage: "准备就绪".to_string(),
            parse_generation: 0,
            parse_cancel: None,
            parse_task: None,
            error_banner: None,
            account_banner: None,
            has_saved_account,
            current_entry: None,
            results: Vec::new(),
            result_title: String::new(),
            result_summary: String::new(),
            result_text: String::new(),
            result_additional_info: String::new(),
            result_used_image_fallback: false,
            result_fallback_reason: String::new(),
            active_filter: ParserFilter::All,
            selected_group_keys: HashSet::new(),
            selected_quality: HashMap::new(),
            downloads: HashMap::new(),
            history,
            local_data,
            history_cover_urls,
            thumbnails: HashMap::new(),
            thumbnail_sizes: HashMap::new(),
            requested_thumbnails: HashSet::new(),
            failed_thumbnails: HashSet::new(),
            parse_video_path: initial_parse_video,
            _subs: subs,
            background_tasks: Vec::new(),
        }
    }

    /// 当前选择解析源对应的平台提示文案。
    pub fn supported_platforms_text(&self) -> &'static str {
        if self.parse_source == SOURCE_PARSE_VIDEO {
            PARSE_VIDEO_PLATFORMS_SHORT
        } else {
            FLYPARSE_PLATFORMS_SHORT
        }
    }

    /// 当前选择解析源对应的平台悬停提示。
    pub fn supported_platforms_tooltip(&self) -> &'static str {
        if self.parse_source == SOURCE_PARSE_VIDEO {
            PARSE_VIDEO_PLATFORMS_TOOLTIP
        } else {
            FLYPARSE_PLATFORMS_TOOLTIP
        }
    }

    pub fn is_flyparse(&self) -> bool {
        self.parse_source == SOURCE_FLYPARSE
    }

    pub fn is_auto_mode(&self) -> bool {
        self.download_mode == MODE_AUTOMATIC
    }

    /// 切换解析源并持久化（严格按用户选择保存，绝不自动回退）。
    pub fn set_parse_source(&mut self, source: &str, cx: &mut Context<Self>) {
        let parser = cx.global::<AppState>().parser.clone();
        let normalized = parser.normalize_source(source);
        let notify = normalized != self.parse_source;
        self.parse_source = normalized.clone();
        self.local_data.options.parse_source = normalized;
        if notify {
            let message = if self.parse_source == SOURCE_PARSE_VIDEO {
                "已切换解析源：parse-video（本地免账号，不支持微信视频号）"
            } else {
                "已切换解析源：flyparse（需使用自己的账号）"
            };
            AppState::toast(ToastSpec::new(message, ToastSeverity::Info), cx);
        }
        self.persist_store(cx);
        cx.notify();
    }

    /// 切换下载模式并持久化。
    pub fn set_download_mode(&mut self, mode: &str, cx: &mut Context<Self>) {
        let normalized = normalize_download_mode(mode);
        self.download_mode = normalized.clone();
        self.local_data.options.download_mode = normalized;
        AppState::toast(
            ToastSpec::new(
                if self.download_mode == MODE_AUTOMATIC {
                    "已切换为自动下载：解析后按勾选类型自动下载"
                } else {
                    "已切换为「先预览」：解析后需手动勾选确认"
                },
                ToastSeverity::Info,
            ),
            cx,
        );
        self.persist_store(cx);
        cx.notify();
    }

    pub fn set_auto_audio(&mut self, value: bool, cx: &mut Context<Self>) {
        self.auto_audio = value;
        self.local_data.options.auto_download_audio = value;
        self.persist_store(cx);
        cx.notify();
    }

    pub fn set_auto_video(&mut self, value: bool, cx: &mut Context<Self>) {
        self.auto_video = value;
        self.local_data.options.auto_download_video = value;
        self.persist_store(cx);
        cx.notify();
    }

    pub fn set_auto_image(&mut self, value: bool, cx: &mut Context<Self>) {
        self.auto_image = value;
        self.local_data.options.auto_download_image = value;
        self.persist_store(cx);
        cx.notify();
    }

    pub fn set_auto_text(&mut self, value: bool, cx: &mut Context<Self>) {
        self.auto_text = value;
        self.local_data.options.auto_download_text = value;
        self.persist_store(cx);
        cx.notify();
    }

    pub fn set_open_folder_after_download(&mut self, value: bool, cx: &mut Context<Self>) {
        self.open_folder_after_download = value;
        self.local_data.options.open_folder_after_download = value;
        self.persist_store(cx);
        cx.notify();
    }

    /// 选择下载目录。
    pub fn choose_download_directory(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let _ = window;
        let picked = cx
            .global::<AppState>()
            .platform
            .dialogs
            .pick_folder("选择下载目录");
        if let Some(path) = picked {
            self.download_directory = path.to_string_lossy().into_owned();
            self.local_data.options.download_directory = self.download_directory.clone();
            self.persist_store(cx);
            cx.notify();
        }
    }

    pub fn paste_from_clipboard(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let text = cx.read_from_clipboard().and_then(|item| item.text());
        if let Some(text) = text
            && !text.trim().is_empty()
        {
            let input = self.links_input.clone();
            input.update(cx, |state, cx| {
                let existing = state.value().to_string();
                let merged = if existing.trim().is_empty() {
                    text
                } else {
                    format!("{}\n{}", existing.trim_end(), text.trim())
                };
                state.set_value(merged, window, cx);
            });
            cx.notify();
        } else {
            AppState::toast(
                ToastSpec::new("剪贴板里没有可用文本", ToastSeverity::Info),
                cx,
            );
        }
    }

    pub fn clear_input(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let input = self.links_input.clone();
        input.update(cx, |state, cx| state.set_value("", window, cx));
        cx.notify();
    }

    /// 新建解析：清空当前结果与选中态，聚焦输入框。
    pub fn new_parse(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        self.clear_results();
        self.error_banner = None;
        let focus = self.links_input.focus_handle(cx);
        window.focus(&focus, cx);
        cx.notify();
    }

    fn clear_results(&mut self) {
        self.current_entry = None;
        self.results.clear();
        self.result_title.clear();
        self.result_summary.clear();
        self.result_text.clear();
        self.result_additional_info.clear();
        self.result_used_image_fallback = false;
        self.result_fallback_reason.clear();
        self.selected_group_keys.clear();
        self.selected_quality.clear();
        self.active_filter = ParserFilter::All;
    }

    /// 开始解析输入框中的全部链接（严格使用当前选中的解析源）。
    pub fn start_parse(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_parsing {
            AppState::toast(
                ToastSpec::new("正在解析，请稍候或先停止当前任务", ToastSeverity::Info),
                cx,
            );
            return;
        }
        let raw = self.links_input.read(cx).value().to_string();
        if raw.trim().is_empty() {
            self.error_banner = Some((
                NoticeSeverity::Warning,
                "请先粘贴链接".to_string(),
                "请先粘贴链接或分享文本。".to_string(),
            ));
            cx.notify();
            return;
        }
        let parser = cx.global::<AppState>().parser.clone();
        let links = parser.extract_links(&raw);
        if links.is_empty() {
            self.error_banner = Some((
                NoticeSeverity::Warning,
                "未找到链接".to_string(),
                "没有找到可解析的链接，请粘贴包含 http:// 或 https:// 的分享文本。".to_string(),
            ));
            cx.notify();
            return;
        }
        if self.is_flyparse() && !self.has_saved_account {
            self.account_banner = Some((
                NoticeSeverity::Warning,
                "尚未登录飞解析账号".to_string(),
                "当前解析源为 flyparse，请先打开账号管理填写自己的账号；本页不会自动切换到 parse-video。".to_string(),
            ));
        }
        self.error_banner = None;
        self.is_parsing = true;
        self.parse_generation = self.parse_generation.wrapping_add(1);
        let generation = self.parse_generation;
        let cancel = CancelToken::new();
        self.parse_cancel = Some(cancel.clone());
        self.clear_results();
        self.parse_stage = format!("正在使用 {} 解析…", self.parse_source);
        self.persist_store(cx);
        cx.notify();

        let selected_source = self.parse_source.clone();
        let exe = self
            .parse_video_path
            .as_ref()
            .map(|p| p.to_string_lossy().into_owned())
            .unwrap_or_default();
        let parser_for_task = parser.clone();
        let task = cx.spawn_in(window, async move |this, cx| {
            for link in links {
                if cancel.is_cancelled() || cancel.status() != 0 {
                    break;
                }
                let parser_call = parser_for_task.clone();
                let link_for_task = link.clone();
                let source_for_task = selected_source.clone();
                let exe_for_task = exe.clone();
                let result = cx
                    .background_executor()
                    .spawn(async move {
                        parser_call.parse_link(&link_for_task, &source_for_task, &exe_for_task)
                    })
                    .await;
                let still_current = this
                    .update_in(cx, |page, window, cx| {
                        if page.parse_generation != generation {
                            return false;
                        }
                        page.handle_parse_result(&link, &selected_source, result, window, cx);
                        true
                    })
                    .unwrap_or(false);
                if !still_current {
                    break;
                }
            }
            let _ = this.update_in(cx, |page, _, cx| {
                if page.parse_generation == generation {
                    page.is_parsing = false;
                    page.parse_cancel = None;
                    page.parse_stage = "准备就绪".to_string();
                    cx.notify();
                }
            });
        });
        self.parse_task = Some(task);
    }

    /// 停止解析。
    pub fn stop_parse(&mut self, cx: &mut Context<Self>) {
        if !self.is_parsing {
            return;
        }
        self.parse_generation = self.parse_generation.wrapping_add(1);
        if let Some(token) = self.parse_cancel.take() {
            token.cancel();
        }
        self.is_parsing = false;
        self.parse_stage = "准备就绪".to_string();
        self.error_banner = Some((
            NoticeSeverity::Info,
            "已停止解析".to_string(),
            "已停止解析，可以直接输入新链接。".to_string(),
        ));
        self.persist_store(cx);
        cx.notify();
    }

    fn handle_parse_result(
        &mut self,
        link: &str,
        source: &str,
        result: Result<ParserParseResponse, String>,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let created_at = AssetParserService::now_iso_compact();
        match result {
            Ok(resp) => {
                let is_empty = resp.media_items.is_empty();
                let title = if resp.title.trim().is_empty() {
                    link_display_name(link)
                } else {
                    resp.title.trim().to_string()
                };
                let summary = if is_empty {
                    format!("结果为空，{source} 没有返回可用素材或文案。")
                } else if resp.summary.trim().is_empty() {
                    format!("{source} 解析完成")
                } else {
                    resp.summary.clone()
                };
                let entry = ParserHistoryEntry {
                    id: uuid::Uuid::new_v4().simple().to_string(),
                    created_at,
                    link: link.to_string(),
                    source: source.to_string(),
                    title,
                    text: resp.text.clone(),
                    additional_info: resp.additional_info.clone(),
                    summary,
                    status: if is_empty {
                        "结果为空"
                    } else {
                        "解析完成"
                    }
                    .to_string(),
                    thumbnail_cache_file: String::new(),
                    used_image_fallback: resp.used_image_fallback,
                    items: resp.media_items.clone(),
                };
                self.history.insert(0, entry.clone());
                self.display_entry(&entry, false, cx);
                if self.is_auto_mode() && !is_empty {
                    self.auto_download_after_parse(window, cx);
                }
                self.persist_store(cx);
            }
            Err(message) => {
                let entry = ParserHistoryEntry {
                    id: uuid::Uuid::new_v4().simple().to_string(),
                    created_at,
                    link: link.to_string(),
                    source: source.to_string(),
                    title: link_display_name(link),
                    text: String::new(),
                    additional_info: String::new(),
                    summary: message.clone(),
                    status: "解析失败".to_string(),
                    thumbnail_cache_file: String::new(),
                    used_image_fallback: false,
                    items: Vec::new(),
                };
                self.history.insert(0, entry);
                self.error_banner = Some((
                    NoticeSeverity::Error,
                    format!("解析失败（{source}）"),
                    format!("{message} 未自动切换解析源，可手动切换后重试。"),
                ));
                self.persist_store(cx);
            }
        }
        cx.notify();
    }

    /// 展示一条历史/解析结果（重置筛选与选中态）。
    pub fn display_entry(
        &mut self,
        entry: &ParserHistoryEntry,
        keep_filter: bool,
        cx: &mut Context<Self>,
    ) {
        self.current_entry = Some(entry.clone());
        self.results = entry.items.clone();
        self.result_title = entry.title.clone();
        self.result_summary = entry.summary.clone();
        self.result_text = entry.text.clone();
        self.result_additional_info = entry.additional_info.clone();
        self.result_used_image_fallback = entry.used_image_fallback;
        self.result_fallback_reason = String::new();
        self.selected_group_keys.clear();
        self.selected_quality.clear();
        if !keep_filter {
            self.active_filter = ParserFilter::All;
        }
        cx.notify();
    }

    fn auto_download_after_parse(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let groups = self.build_groups();
        let selected: Vec<ParserMediaItem> = groups
            .iter()
            .filter_map(|group| {
                let item = group.variants.first()?;
                let enabled = match group.media_type.as_str() {
                    "音频" => self.auto_audio,
                    "视频" => self.auto_video,
                    "图片" => self.auto_image,
                    _ => false,
                };
                enabled.then(|| item.clone())
            })
            .collect();
        if selected.is_empty() {
            AppState::toast(
                ToastSpec::new(
                    "自动模式未勾选下载内容，仅展示解析结果",
                    ToastSeverity::Info,
                ),
                cx,
            );
            return;
        }
        for item in &selected {
            let key = media_download_key(item);
            if !self.is_downloading(&key) {
                self.start_download(item, window, cx);
            }
        }
        AppState::toast(
            ToastSpec::new(
                format!("已自动加入下载队列（{} 项）", selected.len()),
                ToastSeverity::Info,
            ),
            cx,
        );
    }

    // ---------------- 结果分组与筛选选中 ----------------

    /// 按 `group_key` 分组结果并生成展示名。
    pub fn build_groups(&self) -> Vec<ParserMediaGroup> {
        let mut order: Vec<String> = Vec::new();
        let mut map: HashMap<String, Vec<ParserMediaItem>> = HashMap::new();
        for item in &self.results {
            let key = if item.group_key.trim().is_empty() {
                item.url.trim().to_string()
            } else {
                item.group_key.trim().to_string()
            };
            if key.is_empty() {
                continue;
            }
            if !map.contains_key(&key) {
                order.push(key.clone());
            }
            map.entry(key).or_default().push(item.clone());
        }
        let mut name_counts: HashMap<String, usize> = HashMap::new();
        for key in &order {
            if let Some(first) = map.get(key).and_then(|items| items.first()) {
                let name = first.name.trim();
                if !name.is_empty() && !is_generic_name(name) {
                    *name_counts.entry(name.to_lowercase()).or_insert(0) += 1;
                }
            }
        }
        let mut groups = Vec::new();
        for (idx, key) in order.into_iter().enumerate() {
            let Some(variants) = map.remove(&key) else {
                continue;
            };
            let Some(first) = variants.first() else {
                continue;
            };
            let media_type = first.media_type.trim().to_string();
            let raw_name = first.name.trim().to_string();
            let display_name = if raw_name.is_empty()
                || is_generic_name(&raw_name)
                || name_counts
                    .get(&raw_name.to_lowercase())
                    .copied()
                    .unwrap_or(0)
                    > 1
            {
                let label = if media_type.is_empty() {
                    "素材"
                } else {
                    media_type.as_str()
                };
                format!("{label} {}", idx + 1)
            } else {
                raw_name
            };
            groups.push(ParserMediaGroup {
                key,
                display_name,
                media_type,
                variants,
            });
        }
        groups
    }

    /// 返回当前筛选下可见的素材分组。
    pub fn visible_groups(&self) -> Vec<ParserMediaGroup> {
        let filter = self.active_filter;
        self.build_groups()
            .into_iter()
            .filter(|group| match filter.media_type() {
                None => true,
                Some(kind) => group.media_type == kind,
            })
            .collect()
    }

    /// 各类型数量：全部、图片、视频、音频。
    pub fn filter_counts(&self) -> (usize, usize, usize, usize) {
        let groups = self.build_groups();
        let all = groups.len();
        let images = groups.iter().filter(|g| g.media_type == "图片").count();
        let videos = groups.iter().filter(|g| g.media_type == "视频").count();
        let audio = groups.iter().filter(|g| g.media_type == "音频").count();
        (all, images, videos, audio)
    }

    pub fn set_filter(&mut self, filter: ParserFilter, cx: &mut Context<Self>) {
        self.active_filter = filter;
        cx.notify();
    }

    pub fn toggle_group_selected(&mut self, group_key: &str, cx: &mut Context<Self>) {
        if !self.selected_group_keys.remove(group_key) {
            self.selected_group_keys.insert(group_key.to_string());
        }
        cx.notify();
    }

    pub fn set_group_selected(&mut self, group_key: &str, selected: bool, cx: &mut Context<Self>) {
        if selected {
            self.selected_group_keys.insert(group_key.to_string());
        } else {
            self.selected_group_keys.remove(group_key);
        }
        cx.notify();
    }

    pub fn selected_count(&self) -> usize {
        self.selected_group_keys.len()
    }

    /// 全选 / 清空 / 仅视频 / 仅图片。
    pub fn select_all_groups(&mut self, cx: &mut Context<Self>) {
        self.selected_group_keys = self.build_groups().into_iter().map(|g| g.key).collect();
        cx.notify();
    }

    pub fn clear_selection(&mut self, cx: &mut Context<Self>) {
        self.selected_group_keys.clear();
        cx.notify();
    }

    pub fn select_groups_by_type(&mut self, media_type: &str, cx: &mut Context<Self>) {
        self.selected_group_keys = self
            .build_groups()
            .into_iter()
            .filter(|g| g.media_type == media_type)
            .map(|g| g.key)
            .collect();
        cx.notify();
    }

    pub fn variant_index(&self, group: &ParserMediaGroup) -> usize {
        self.selected_quality
            .get(&group.key)
            .copied()
            .unwrap_or(0)
            .min(group.variants.len().saturating_sub(1))
    }

    pub fn cycle_quality(&mut self, group_key: &str, cx: &mut Context<Self>) {
        let groups = self.build_groups();
        let Some(group) = groups.iter().find(|g| g.key == group_key) else {
            return;
        };
        if group.variants.is_empty() {
            return;
        }
        let next = (self.variant_index(group) + 1) % group.variants.len();
        self.selected_quality.insert(group_key.to_string(), next);
        cx.notify();
    }

    /// 复制素材链接到剪贴板。
    pub fn copy_media_link(&mut self, url: &str, cx: &mut Context<Self>) {
        if url.trim().is_empty() {
            return;
        }
        cx.write_to_clipboard(gpui_kit::ClipboardItem::new_string(url.to_string()));
        AppState::toast(ToastSpec::new("素材链接已复制", ToastSeverity::Success), cx);
        cx.notify();
    }

    /// 复制结果文案。
    pub fn copy_result_text(&mut self, cx: &mut Context<Self>) {
        if self.result_text.trim().is_empty() {
            return;
        }
        cx.write_to_clipboard(gpui_kit::ClipboardItem::new_string(
            self.result_text.clone(),
        ));
        AppState::toast(ToastSpec::new("文案已复制", ToastSeverity::Success), cx);
        cx.notify();
    }

    // ---------------- 缩略图 ----------------

    /// 确保某缩略图后台拉取并解码（渲染前调用）。
    pub fn ensure_thumbnail(
        &mut self,
        key: &str,
        thumb_url: &str,
        original_link: &str,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if thumb_url.trim().is_empty()
            || self.thumbnails.contains_key(key)
            || self.requested_thumbnails.contains(key)
            || self.failed_thumbnails.contains(key)
        {
            return;
        }
        self.requested_thumbnails.insert(key.to_string());
        let parser = cx.global::<AppState>().parser.clone();
        let key_owned = key.to_string();
        let url = thumb_url.to_string();
        let link = original_link.to_string();
        let task = cx.spawn_in(window, async move |this, cx| {
            let fetched = cx
                .background_executor()
                .spawn(async move { parser.fetch_thumbnail_cached(&url, &link) })
                .await;
            let decoded = fetched.and_then(|(_, bytes)| decode_thumbnail(&bytes));
            let _ = this.update_in(cx, |page, window, cx| {
                if let Some((image, size)) = decoded {
                    if let Some(old) = page.thumbnails.insert(key_owned.clone(), image) {
                        let _ = window.drop_image(old);
                    }
                    page.thumbnail_sizes.insert(key_owned.clone(), size);
                } else {
                    page.failed_thumbnails.insert(key_owned.clone());
                }
                page.requested_thumbnails.remove(&key_owned);
                cx.notify();
            });
        });
        self.background_tasks.push(task);
    }

    /// 历史记录封面：优先读取 `ThumbnailCacheFile` 指向的本机缓存，缺失时回退到封面 URL。
    pub fn ensure_history_thumbnail(
        &mut self,
        key: &str,
        cache_file: &str,
        cover_url: &str,
        original_link: &str,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if self.thumbnails.contains_key(key)
            || self.requested_thumbnails.contains(key)
            || self.failed_thumbnails.contains(key)
        {
            return;
        }
        let file = cache_file.trim();
        let cover = cover_url.trim();
        if !file.is_empty() {
            let dir = cx
                .global::<AppState>()
                .platform
                .paths
                .parser_thumbnails_dir();
            let path = Path::new(file).file_name().map(|name| dir.join(name));
            if let Some(path) = path {
                self.requested_thumbnails.insert(key.to_string());
                let key_owned = key.to_string();
                let cover_owned = cover.to_string();
                let link_owned = original_link.to_string();
                let task = cx.spawn_in(window, async move |this, cx| {
                    let decoded = cx
                        .background_executor()
                        .spawn(async move {
                            let bytes = std::fs::read(&path).ok()?;
                            decode_thumbnail(&bytes)
                        })
                        .await;
                    let _ = this.update_in(cx, |page, window, cx| {
                        if let Some((image, size)) = decoded {
                            if let Some(old) = page.thumbnails.insert(key_owned.clone(), image) {
                                let _ = window.drop_image(old);
                            }
                            page.thumbnail_sizes.insert(key_owned.clone(), size);
                            page.requested_thumbnails.remove(&key_owned);
                        } else {
                            page.requested_thumbnails.remove(&key_owned);
                            if !cover_owned.is_empty() {
                                page.ensure_thumbnail(
                                    &key_owned,
                                    &cover_owned,
                                    &link_owned,
                                    window,
                                    cx,
                                );
                            } else {
                                page.failed_thumbnails.insert(key_owned.clone());
                            }
                        }
                        cx.notify();
                    });
                });
                self.background_tasks.push(task);
                return;
            }
        }
        if !cover.is_empty() {
            self.ensure_thumbnail(key, cover, original_link, window, cx);
        } else {
            self.failed_thumbnails.insert(key.to_string());
        }
    }

    // ---------------- 下载 ----------------

    pub fn is_downloading(&self, key: &str) -> bool {
        self.downloads.get(key).is_some_and(|state| state.is_active)
    }

    /// 下载当前结果中所有已选分组（使用每组当前选中的清晰度变体）。
    pub fn download_selected(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.selected_group_keys.is_empty() {
            AppState::toast(
                ToastSpec::new("先勾选要下载的素材", ToastSeverity::Info),
                cx,
            );
            return;
        }
        let groups = self.build_groups();
        let items: Vec<ParserMediaItem> = groups
            .iter()
            .filter(|g| self.selected_group_keys.contains(&g.key))
            .filter_map(|g| {
                let idx = self.variant_index(g);
                g.variants.get(idx).cloned()
            })
            .collect();
        if items.is_empty() {
            return;
        }
        for item in &items {
            let key = media_download_key(item);
            if !self.is_downloading(&key) {
                self.start_download(item, window, cx);
            }
        }
        self.persist_store(cx);
        cx.notify();
    }

    /// 发起单项下载（TaskHub 任务 + CancelToken + 字节进度）。
    pub fn start_download(
        &mut self,
        item: &ParserMediaItem,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let key = media_download_key(item);
        if self.is_downloading(&key) {
            AppState::toast(ToastSpec::new("该素材正在下载", ToastSeverity::Info), cx);
            return;
        }
        let Some(entry) = self.current_entry.clone() else {
            AppState::toast(ToastSpec::new("请先解析链接", ToastSeverity::Warning), cx);
            return;
        };
        let parser = cx.global::<AppState>().parser.clone();
        let dest_dir = if self.download_directory.trim().is_empty() {
            cx.global::<AppState>().platform.paths.downloads_dir()
        } else {
            PathBuf::from(&self.download_directory)
        };
        let hub = cx.global::<AppState>().task_hub.clone();
        let handle = match hub.begin(
            PageId::AssetParser,
            format!("下载 {}", item.name.trim()),
            true,
        ) {
            Ok(handle) => handle,
            Err(err) => {
                self.error_banner = Some((
                    NoticeSeverity::Error,
                    "无法开始下载".to_string(),
                    err.to_string(),
                ));
                cx.notify();
                return;
            }
        };
        let token = CancelToken::new();
        self.downloads
            .insert(key.clone(), DownloadState::queued(token.clone()));
        if let Err(err) = self.persist_store_silent(cx) {
            self.error_banner =
                Some((NoticeSeverity::Warning, "保存本机记录失败".to_string(), err));
        }
        cx.notify();

        let item_for_task = item.clone();
        let entry_title = entry.title.clone();
        let entry_link = entry.link.clone();
        let source = if entry.source.trim().is_empty() {
            self.parse_source.clone()
        } else {
            entry.source.clone()
        };
        let key_for_task = key.clone();
        let shared_progress = Arc::new(Mutex::new(SharedDownloadProgress {
            done: 0,
            total: None,
        }));
        let shared_for_worker = shared_progress.clone();
        let (tx, rx) = smol::channel::unbounded::<DownloadWorkerMsg>();
        let task = cx.spawn_in(window, async move |this, cx| {
            let worker = cx.background_executor().spawn(async move {
                let tx_progress = tx.clone();
                let handle_ref = &handle;
                let progress_cb = move |done: u64, total: Option<u64>| {
                    if let Ok(mut guard) = shared_for_worker.lock() {
                        guard.done = done;
                        guard.total = total;
                    }
                    let percent = total
                        .filter(|t| *t > 0)
                        .map(|t| (done as f64 / t as f64 * 100.0).clamp(0.0, 100.0));
                    handle_ref.report(percent, format!("{done} 字节"));
                    let _ = tx_progress.try_send(DownloadWorkerMsg::Progress { done, total });
                };
                let result = parser.download_media_item(
                    &entry_title,
                    &entry_link,
                    &source,
                    &item_for_task,
                    &dest_dir,
                    token,
                    &progress_cb,
                );
                let _ = tx.try_send(DownloadWorkerMsg::Done(result.clone()));
                drop(handle);
                result
            });
            let mut final_result: Result<String, String> = Err("下载任务已结束".to_string());
            while let Ok(msg) = rx.recv().await {
                match msg {
                    DownloadWorkerMsg::Progress { done, total } => {
                        let percent = total
                            .filter(|t| *t > 0)
                            .map(|t| ((done as f32 / t as f32) * 100.0).clamp(0.0, 100.0));
                        let _ = this.update_in(cx, |page, _, cx| {
                            if let Some(state) = page.downloads.get_mut(&key_for_task)
                                && state.is_active
                            {
                                if percent.is_some() {
                                    state.progress = percent;
                                }
                                let size_text = match total {
                                    Some(t) => format!("{} / {} 字节", done, t),
                                    None => format!("{done} 字节"),
                                };
                                state.status = format!("下载中 · {size_text}");
                                cx.notify();
                            }
                        });
                    }
                    DownloadWorkerMsg::Done(result) => {
                        final_result = result;
                        break;
                    }
                }
            }
            // 避免未使用告警并确保后台任务完成回收。
            let _ = worker.await;
            let cancelled = arc_cancelled(&final_result);
            let _ = this.update_in(cx, |page, _, cx| {
                let mut open_folder: Option<PathBuf> = None;
                if let Some(state) = page.downloads.get_mut(&key_for_task) {
                    state.is_active = false;
                    state.token = CancelToken::new();
                    match &final_result {
                        Ok(path) => {
                            state.progress = Some(100.0);
                            state.is_done = true;
                            state.is_cancelled = false;
                            state.error = None;
                            state.status = "下载完成".to_string();
                            if page.open_folder_after_download {
                                open_folder = Path::new(path).parent().map(|p| p.to_path_buf());
                            }
                        }
                        Err(err) => {
                            state.is_done = false;
                            if cancelled || err.contains("取消") {
                                state.is_cancelled = true;
                                state.status = "已取消".to_string();
                                state.error = None;
                            } else {
                                state.is_cancelled = false;
                                state.status = "下载失败".to_string();
                                state.error = Some(err.clone());
                            }
                        }
                    }
                }
                if let Some(dir) = open_folder {
                    let _ = cx.global::<AppState>().platform.shell.open_folder(&dir);
                }
                if let Err(err) = page.persist_store_silent(cx) {
                    page.error_banner =
                        Some((NoticeSeverity::Warning, "保存本机记录失败".to_string(), err));
                }
                cx.notify();
            });
        });
        self.background_tasks.push(task);
    }

    /// 取消单项下载。
    pub fn cancel_download(&mut self, key: &str, cx: &mut Context<Self>) {
        if let Some(state) = self.downloads.get_mut(key)
            && state.is_active
        {
            state.token.cancel();
            state.status = "正在取消…".to_string();
            cx.notify();
        }
    }

    // ---------------- 历史记录 ----------------

    /// 刷新历史：从本机存储补充尚未载入的历史条目。
    pub fn refresh_history(&mut self, cx: &mut Context<Self>) {
        let parser = cx.global::<AppState>().parser.clone();
        let history_compat = {
            let paths = cx
                .global::<AppState>()
                .platform
                .paths
                .parser_history_candidates();
            read_history_compat(&paths)
        };
        let mut latest = parser.load_local_store();
        merge_history_compat(&mut latest.history, &history_compat);
        for entry in &latest.history {
            let cover = cover_url_for_entry(entry, history_compat.get(entry.id.trim()));
            if !cover.is_empty() {
                self.history_cover_urls.insert(entry.id.clone(), cover);
            }
        }
        let existing: HashSet<String> = self.history.iter().map(|e| e.id.clone()).collect();
        let mut added = 0usize;
        for entry in latest.history {
            if existing.contains(&entry.id) {
                continue;
            }
            self.history.push(entry);
            added += 1;
        }
        self.history = sorted_history(std::mem::take(&mut self.history));
        self.local_data.history = self.history.clone();
        if added > 0 {
            AppState::toast(
                ToastSpec::new(format!("已刷新历史，新增 {added} 条"), ToastSeverity::Info),
                cx,
            );
        }
        cx.notify();
    }

    /// 重新解析某条历史记录。
    pub fn reparse_history(&mut self, entry_id: &str, window: &mut Window, cx: &mut Context<Self>) {
        let Some(mut entry) = self.history.iter().find(|e| e.id == entry_id).cloned() else {
            return;
        };
        if entry.link.trim().is_empty() {
            let history_compat = {
                let paths = cx
                    .global::<AppState>()
                    .platform
                    .paths
                    .parser_history_candidates();
                read_history_compat(&paths)
            };
            if let Some(raw) = history_compat.get(entry.id.trim()) {
                let candidate = if !raw.original_link.trim().is_empty() {
                    raw.original_link.trim()
                } else {
                    raw.link.trim()
                };
                if !candidate.is_empty() {
                    entry.link = candidate.to_string();
                }
                if entry.items.is_empty() && !raw.media_items.is_empty() {
                    entry.items = raw.media_items.iter().map(raw_to_media_item).collect();
                }
            }
        }
        if !entry.link.trim().is_empty() {
            for item in &mut self.history {
                if item.id == entry_id {
                    if item.link.trim().is_empty() {
                        item.link = entry.link.clone();
                    }
                    if item.items.is_empty() && !entry.items.is_empty() {
                        item.items = entry.items.clone();
                    }
                }
            }
            self.local_data.history = self.history.clone();
        }
        let input = self.links_input.clone();
        input.update(cx, |state, cx| {
            state.set_value(entry.link.clone(), window, cx);
        });
        self.start_parse(window, cx);
    }

    /// 重新下载某条历史记录的全部素材。
    pub fn redownload_history(
        &mut self,
        entry_id: &str,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let Some(entry) = self.history.iter().find(|e| e.id == entry_id).cloned() else {
            return;
        };
        if entry.items.is_empty() {
            AppState::toast(
                ToastSpec::new("这条历史记录没有可重新下载的素材", ToastSeverity::Info),
                cx,
            );
            return;
        }
        self.display_entry(&entry, false, cx);
        self.select_all_groups(cx);
        self.download_selected(window, cx);
    }

    /// 删除某条历史记录并持久化。
    pub fn delete_history(&mut self, entry_id: &str, cx: &mut Context<Self>) {
        self.history.retain(|e| e.id != entry_id);
        self.local_data.history.retain(|e| e.id != entry_id);
        let is_current = self
            .current_entry
            .as_ref()
            .is_some_and(|e| e.id == entry_id);
        if is_current {
            for key in self.downloads.keys() {
                if let Some(state) = self.downloads.get(key) {
                    state.token.cancel();
                }
            }
            self.downloads.clear();
            self.clear_results();
        }
        self.persist_store(cx);
        cx.notify();
    }

    /// 向历史写入一条记录（测试与内部解析共用）。
    pub fn push_history_entry(&mut self, entry: ParserHistoryEntry, cx: &mut Context<Self>) {
        self.history.insert(0, entry);
        self.local_data.history = self.history.clone();
        self.persist_store(cx);
        cx.notify();
    }

    // ---------------- 账号弹窗 ----------------

    pub fn open_account_dialog(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let modal = self.account_modal.clone();
        modal.update(cx, |modal, cx| modal.open(window, cx));
        cx.notify();
    }

    // ---------------- 持久化 ----------------

    fn persist_store_silent(&mut self, cx: &mut Context<Self>) -> Result<(), String> {
        self.sync_store_options();
        self.local_data.history = self.history.clone();
        let parser = cx.global::<AppState>().parser.clone();
        parser.save_local_store(&self.local_data)
    }

    fn sync_store_options(&mut self) {
        self.local_data.options.parse_source = self.parse_source.clone();
        self.local_data.options.download_mode = self.download_mode.clone();
        self.local_data.options.download_directory = self.download_directory.clone();
        self.local_data.options.open_folder_after_download = self.open_folder_after_download;
        self.local_data.options.auto_download_audio = self.auto_audio;
        self.local_data.options.auto_download_video = self.auto_video;
        self.local_data.options.auto_download_image = self.auto_image;
        self.local_data.options.auto_download_text = self.auto_text;
    }

    fn persist_store(&mut self, cx: &mut Context<Self>) {
        self.sync_store_options();
        self.local_data.history = self.history.clone();
        let parser = cx.global::<AppState>().parser.clone();
        if let Err(err) = parser.save_local_store(&self.local_data)
            && self.error_banner.is_none()
        {
            self.error_banner =
                Some((NoticeSeverity::Warning, "保存本机记录失败".to_string(), err));
        }
    }
}

impl StudioPage for AssetParserPage {
    fn on_enter(&mut self, _param: Option<NavParam>, window: &mut Window, cx: &mut Context<Self>) {
        window.focus(&self.focus_handle, cx);
        cx.notify();
    }

    fn blocks_shell_shortcuts(&self, cx: &App) -> bool {
        if self.links_focused {
            return true;
        }
        if self.account_modal.read(cx).open {
            return true;
        }
        false
    }
}

impl Focusable for AssetParserPage {
    fn focus_handle(&self, _: &App) -> FocusHandle {
        self.focus_handle.clone()
    }
}

#[derive(Debug, Default, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
struct RawHistoryFile {
    history: Vec<RawHistoryEntry>,
}

#[derive(Debug, Default, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
struct RawHistoryEntry {
    id: String,
    original_link: String,
    link: String,
    thumbnail_url: String,
    thumbnail_cache_file: String,
    #[serde(alias = "Items", alias = "items")]
    media_items: Vec<RawMediaItem>,
}

impl RawHistoryEntry {
    fn has_core(&self) -> bool {
        !self.original_link.trim().is_empty()
            || !self.link.trim().is_empty()
            || !self.media_items.is_empty()
            || !self.thumbnail_cache_file.trim().is_empty()
            || !self.thumbnail_url.trim().is_empty()
    }
}

#[derive(Debug, Default, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
struct RawMediaItem {
    #[serde(alias = "id")]
    id: Option<String>,
    #[serde(alias = "group_key")]
    group_key: String,
    #[serde(alias = "cover_group_id")]
    cover_group_id: Option<String>,
    #[serde(alias = "cover_group_scope")]
    cover_group_scope: Option<String>,
    #[serde(alias = "name")]
    name: String,
    #[serde(alias = "url")]
    url: String,
    #[serde(alias = "thumbnail_url")]
    thumbnail_url: String,
    #[serde(rename = "Type", alias = "type", alias = "media_type")]
    media_type: String,
    #[serde(alias = "quality")]
    quality: String,
    #[serde(alias = "bitrate")]
    bitrate: String,
    #[serde(alias = "format")]
    format: String,
    #[serde(alias = "size")]
    size: String,
}

fn raw_to_media_item(raw: &RawMediaItem) -> ParserMediaItem {
    ParserMediaItem {
        group_key: raw.group_key.clone(),
        cover_group_id: raw.cover_group_id.clone(),
        cover_group_scope: raw.cover_group_scope.clone(),
        name: raw.name.clone(),
        url: raw.url.clone(),
        thumbnail_url: raw.thumbnail_url.clone(),
        media_type: raw.media_type.clone(),
        quality: raw.quality.clone(),
        bitrate: raw.bitrate.clone(),
        format: raw.format.clone(),
        size: raw.size.clone(),
        id: raw.id.clone().filter(|v| !v.trim().is_empty()),
    }
}

/// 读取所有候选历史文件中的 WinUI 兼容字段（`OriginalLink` / `MediaItems` 等）。
fn read_history_compat(candidates: &[PathBuf]) -> HashMap<String, RawHistoryEntry> {
    let mut out: HashMap<String, RawHistoryEntry> = HashMap::new();
    for path in candidates {
        let Ok(raw) = std::fs::read_to_string(path) else {
            continue;
        };
        let entries = serde_json::from_str::<RawHistoryFile>(&raw)
            .map(|file| file.history)
            .or_else(|_| serde_json::from_str::<Vec<RawHistoryEntry>>(&raw));
        let Ok(entries) = entries else {
            continue;
        };
        for entry in entries {
            let id = entry.id.trim().to_string();
            if id.is_empty() {
                continue;
            }
            let replace = match out.get(&id) {
                None => true,
                Some(existing) => !existing.has_core() && entry.has_core(),
            };
            if replace {
                out.insert(id, entry);
            }
        }
    }
    out
}

fn merge_history_compat(
    entries: &mut [ParserHistoryEntry],
    compat: &HashMap<String, RawHistoryEntry>,
) {
    for entry in entries.iter_mut() {
        let Some(raw) = compat.get(entry.id.trim()) else {
            continue;
        };
        if entry.link.trim().is_empty() {
            let candidate = if !raw.original_link.trim().is_empty() {
                raw.original_link.trim()
            } else {
                raw.link.trim()
            };
            if !candidate.is_empty() {
                entry.link = candidate.to_string();
            }
        }
        if entry.items.is_empty() && !raw.media_items.is_empty() {
            entry.items = raw.media_items.iter().map(raw_to_media_item).collect();
        }
        if entry.thumbnail_cache_file.trim().is_empty()
            && !raw.thumbnail_cache_file.trim().is_empty()
        {
            entry.thumbnail_cache_file = raw.thumbnail_cache_file.trim().to_string();
        }
    }
}

fn cover_url_for_entry(entry: &ParserHistoryEntry, raw: Option<&RawHistoryEntry>) -> String {
    if let Some(raw) = raw
        && !raw.thumbnail_url.trim().is_empty()
    {
        return raw.thumbnail_url.trim().to_string();
    }
    for item in &entry.items {
        if !item.thumbnail_url.trim().is_empty() {
            return item.thumbnail_url.trim().to_string();
        }
    }
    for item in &entry.items {
        if item.media_type == "图片" && !item.url.trim().is_empty() {
            return item.url.trim().to_string();
        }
    }
    if let Some(raw) = raw {
        for item in &raw.media_items {
            if !item.thumbnail_url.trim().is_empty() {
                return item.thumbnail_url.trim().to_string();
            }
        }
        for item in &raw.media_items {
            if item.media_type == "图片" && !item.url.trim().is_empty() {
                return item.url.trim().to_string();
            }
        }
    }
    String::new()
}

fn normalize_download_mode(raw: &str) -> String {
    if raw.eq_ignore_ascii_case(MODE_AUTOMATIC) {
        MODE_AUTOMATIC.to_string()
    } else {
        MODE_MANUAL.to_string()
    }
}

fn sorted_history(mut history: Vec<ParserHistoryEntry>) -> Vec<ParserHistoryEntry> {
    history.sort_by(|a, b| b.created_at.cmp(&a.created_at));
    history
}

fn link_display_name(link: &str) -> String {
    let trimmed = link.trim();
    if trimmed.is_empty() {
        "链接".to_string()
    } else {
        trimmed.to_string()
    }
}

fn is_generic_name(name: &str) -> bool {
    let stem = Path::new(name)
        .file_stem()
        .and_then(|s| s.to_str())
        .unwrap_or(name)
        .trim()
        .to_lowercase();
    matches!(
        stem.as_str(),
        "" | "stodownload"
            | "download"
            | "media"
            | "file"
            | "video"
            | "image"
            | "audio"
            | "untitled"
            | "index"
    )
}

/// 下载状态键（按分组与变体链接区分）。
pub fn media_download_key(item: &ParserMediaItem) -> String {
    let group = if item.group_key.trim().is_empty() {
        item.url.trim()
    } else {
        item.group_key.trim()
    };
    format!("{group}|{}", item.url.trim())
}

/// 供渲染层查询某分组当前变体的下载状态。
pub fn group_download_key(group: &ParserMediaGroup, index: usize) -> Option<String> {
    group.variants.get(index).map(media_download_key)
}

fn arc_cancelled(result: &Result<String, String>) -> bool {
    matches!(result, Err(err) if err.contains("取消"))
}

/// 解码缩略图字节为预乘 BGRA 的 `RenderImage`。
fn decode_thumbnail(bytes: &[u8]) -> Option<(Arc<RenderImage>, (u32, u32))> {
    let decoded = image::load_from_memory(bytes).ok()?;
    let (width, height) = (decoded.width(), decoded.height());
    if width == 0 || height == 0 {
        return None;
    }
    let rgba = decoded.to_rgba8();
    let mut raw = rgba.into_raw();
    for chunk in raw.as_chunks_mut::<4>().0 {
        let a = chunk[3];
        if a == 255 {
            chunk.swap(0, 2);
        } else {
            let alpha = a as u32;
            let r = chunk[0] as u32 * alpha / 255;
            let g = chunk[1] as u32 * alpha / 255;
            let b = chunk[2] as u32 * alpha / 255;
            chunk[0] = b as u8;
            chunk[1] = g as u8;
            chunk[2] = r as u8;
        }
    }
    let buffer = image::RgbaImage::from_raw(width, height, raw)?;
    Some((
        Arc::new(RenderImage::new(vec![image::Frame::new(buffer)])),
        (width, height),
    ))
}

/// 供渲染层计算自适应缩略图高度（108..176，未知尺寸 1:1）。
pub fn adaptive_media_height(size: Option<(u32, u32)>, width: f32) -> f32 {
    match size {
        Some((w, h)) if w > 0 && h > 0 => (width * h as f32 / w as f32).clamp(108.0, 176.0),
        _ => 132.0,
    }
}
