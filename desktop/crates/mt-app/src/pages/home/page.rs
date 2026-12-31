use crate::app_state::AppState;
use crate::pages::home::tiles::HomeTileKind;
use crate::pages::{NavParam, StudioPage};
use crate::shell::toast::{ToastSeverity, ToastSpec};
use gpui_kit::{App, Context, FocusHandle, Focusable, Task, Window};
use mt_services::{HomeLiveSummary, HomeService, UpdateCheckState};
use std::path::PathBuf;
use std::time::{Duration, Instant};

const CLOCK_INTERVAL: Duration = Duration::from_millis(40);
const SUMMARY_INTERVAL: Duration = Duration::from_secs(2);
const MOTION_INTERVAL: Duration = Duration::from_millis(33);

/// 概览首页（`PageId::Home`）。
pub struct HomePage {
    pub focus_handle: FocusHandle,
    pub date_line: String,
    pub greeting_word: &'static str,
    pub clock_text: String,
    pub summary: HomeLiveSummary,
    pub update_banner: Option<String>,
    pub hovered_tile: Option<HomeTileKind>,
    pub hover_started: Option<Instant>,
    clock_task: Option<Task<()>>,
    summary_task: Option<Task<()>>,
    motion_task: Option<Task<()>>,
}

impl HomePage {
    pub fn new(_window: &mut Window, cx: &mut Context<Self>) -> Self {
        let focus_handle = cx.focus_handle();
        let mut page = Self {
            focus_handle,
            date_line: String::new(),
            greeting_word: "早上好",
            clock_text: "00:00:00:00".to_string(),
            summary: HomeLiveSummary::default(),
            update_banner: None,
            hovered_tile: None,
            hover_started: None,
            clock_task: None,
            summary_task: None,
            motion_task: None,
        };
        page.refresh_clock();
        page
    }

    pub fn refresh_clock(&mut self) {
        let (date_line, clock_text, hour) = HomeService::shanghai_clock_parts();
        self.date_line = date_line;
        self.clock_text = clock_text;
        self.greeting_word = HomeService::greeting_word(hour);
    }

    pub fn greeting_line(&self) -> String {
        format!("{}，从哪一步开始？", self.greeting_word)
    }

    pub fn is_clock_running(&self) -> bool {
        self.clock_task.is_some()
    }

    pub fn is_summary_running(&self) -> bool {
        self.summary_task.is_some()
    }

    pub fn is_motion_running(&self) -> bool {
        self.motion_task.is_some()
    }

    pub fn active_timer_count(&self) -> usize {
        usize::from(self.clock_task.is_some())
            + usize::from(self.summary_task.is_some())
            + usize::from(self.motion_task.is_some())
    }

    pub fn is_reduce_motion(cx: &App) -> bool {
        cx.reduce_motion() || cx.global::<AppState>().platform.appearance.reduce_motion()
    }

    fn start_clock_timer(&mut self, cx: &mut Context<Self>) {
        self.clock_task = None;
        let task = cx.spawn(async move |this, cx| {
            loop {
                cx.background_executor().timer(CLOCK_INTERVAL).await;
                let keep = this.update(cx, |page, cx| {
                    page.refresh_clock();
                    cx.notify();
                });
                if keep.is_err() {
                    break;
                }
            }
        });
        self.clock_task = Some(task);
    }

    fn start_summary_timer(&mut self, cx: &mut Context<Self>) {
        self.summary_task = None;
        let state = cx.global::<AppState>();
        let home = state.home.clone();
        let settings = state.settings.clone();
        let tools = state.tools.clone();
        let ingest = state.ingest.clone();
        let timeline = state.timeline.clone();
        let watermark = state.watermark.clone();
        let boss_key = state.boss_key.clone();
        let skip_host_tools = state.platform.paths.is_isolated();

        let task = cx.spawn(async move |this, cx| {
            loop {
                let home_bg = home.clone();
                let settings_bg = settings.clone();
                let tools_bg = tools.clone();
                let ingest_bg = ingest.clone();
                let timeline_bg = timeline.clone();
                let watermark_bg = watermark.clone();
                let boss_bg = boss_key.clone();
                let (summary, banner) = cx
                    .background_executor()
                    .spawn(async move {
                        let summary = home_bg.collect_live_summary(
                            &settings_bg,
                            &tools_bg,
                            &ingest_bg,
                            &timeline_bg,
                            &watermark_bg,
                            &boss_bg,
                            skip_host_tools,
                        );
                        let banner = home_bg.update_banner_hint(UpdateCheckState::UpToDate, None);
                        (summary, banner)
                    })
                    .await;
                let keep = this.update(cx, |page, cx| {
                    page.summary = summary;
                    page.update_banner = banner;
                    cx.notify();
                });
                if keep.is_err() {
                    break;
                }
                cx.background_executor().timer(SUMMARY_INTERVAL).await;
            }
        });
        self.summary_task = Some(task);
    }

    fn ensure_motion_timer(&mut self, cx: &mut Context<Self>) {
        if self.motion_task.is_some() {
            return;
        }
        let task = cx.spawn(async move |this, cx| {
            loop {
                cx.background_executor().timer(MOTION_INTERVAL).await;
                let keep = this.update(cx, |page, cx| {
                    if page.hovered_tile.is_some() {
                        cx.notify();
                    }
                });
                if keep.is_err() {
                    break;
                }
            }
        });
        self.motion_task = Some(task);
    }

    pub fn set_tile_hover(&mut self, tile: HomeTileKind, hovered: bool, cx: &mut Context<Self>) {
        if hovered {
            if Self::is_reduce_motion(cx) {
                self.hovered_tile = None;
                self.hover_started = None;
                self.motion_task = None;
                cx.notify();
                return;
            }
            self.hovered_tile = Some(tile);
            self.hover_started = Some(Instant::now());
            self.ensure_motion_timer(cx);
        } else if self.hovered_tile == Some(tile) {
            self.hovered_tile = None;
            self.hover_started = None;
            self.motion_task = None;
        }
        cx.notify();
    }

    pub fn stop_all_timers(&mut self, cx: &mut Context<Self>) {
        self.clock_task = None;
        self.summary_task = None;
        self.motion_task = None;
        self.hovered_tile = None;
        self.hover_started = None;
        cx.notify();
    }

    pub fn open_tile(&mut self, tile: HomeTileKind, window: &mut Window, cx: &mut Context<Self>) {
        let param = match tile {
            HomeTileKind::Timeline => self
                .summary
                .latest_draft_path
                .clone()
                .map(|path| NavParam::Path(path.into())),
            _ => None,
        };
        AppState::navigate(tile.nav_page(), param, window, cx);
    }

    pub fn drop_paths(
        &mut self,
        tile: HomeTileKind,
        paths: Vec<PathBuf>,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if paths.is_empty() {
            AppState::toast(
                ToastSpec::new("请拖入本地文件或文件夹", ToastSeverity::Info),
                cx,
            );
            return;
        }
        AppState::navigate(tile.nav_page(), Some(NavParam::Paths(paths)), window, cx);
    }
}

impl Focusable for HomePage {
    fn focus_handle(&self, _cx: &App) -> FocusHandle {
        self.focus_handle.clone()
    }
}

impl StudioPage for HomePage {
    fn on_enter(&mut self, _param: Option<NavParam>, window: &mut Window, cx: &mut Context<Self>) {
        self.refresh_clock();
        window.focus(&self.focus_handle, cx);
        self.start_clock_timer(cx);
        self.start_summary_timer(cx);
        cx.notify();
    }

    fn on_leave(&mut self, cx: &mut Context<Self>) {
        self.clock_task = None;
        self.summary_task = None;
        self.motion_task = None;
        self.hovered_tile = None;
        self.hover_started = None;
        cx.notify();
    }
}
