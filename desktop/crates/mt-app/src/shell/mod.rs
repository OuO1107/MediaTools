pub mod dock;
pub mod palette;
pub mod shortcuts;
pub mod sidebar;
pub mod titlebar;
pub mod toast;

use crate::app_state::AppState;
use crate::commands::*;
use crate::pages::{NavParam, PageId, PageSlot};
use crate::shell::palette::{render_command_palette, render_shortcuts_overlay};
use crate::shell::shortcuts::{SHELL_KEY_CONTEXT, page_for_shortcut_index};
use crate::shell::sidebar::render_sidebar;
use crate::shell::titlebar::{TitleBarProps, render_titlebar};
use crate::shell::toast::{ToastQueue, ToastSeverity, ToastSpec, render_toast_overlay};
use crate::task_hub::TaskSnapshot;
use gpui_kit::base::animation::cubic_bezier;
use gpui_kit::{
    Animation, AnimationExt, App, AppContext as _, Context, ElementId, Entity, FocusHandle,
    Focusable, InteractiveElement, IntoElement, ParentElement as _, Render, Styled as _, Task,
    Window, div, prelude::FluentBuilder as _, px,
};
use mt_ui::{
    ActiveTokens as _, InputState, Scheme, ScrollableElement as _, font_size, layout, motion,
};
use std::collections::HashMap;
use std::rc::Rc;
use std::time::Duration;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum OverlayMode {
    None,
    Palette,
    Shortcuts,
}

pub struct AppShell {
    active_page: PageId,
    nav_epoch: u64,
    pages: HashMap<PageId, PageSlot>,
    sidebar_open: bool,
    hovered_dock: Option<usize>,
    overlay: OverlayMode,
    palette_input: Entity<InputState>,
    toasts: ToastQueue,
    toast_timer: Option<Task<()>>,
    cached_tasks: Vec<TaskSnapshot>,
    focus_handle: FocusHandle,
    closing: bool,
    _task_poller: Task<()>,
    _appearance_poller: Task<()>,
}

impl AppShell {
    pub fn new(initial_page: PageId, window: &mut Window, cx: &mut Context<Self>) -> Self {
        let weak_shell = cx.entity().downgrade();
        cx.global_mut::<AppState>().register_shell(weak_shell);

        let mut pages = HashMap::new();
        let first = PageSlot::create(initial_page, window, cx);
        first.on_enter(None, window, cx);
        pages.insert(initial_page, first);

        let palette_input = cx.new(|cx| InputState::new(window, cx).placeholder("搜索页面或命令…"));
        let focus_handle = cx.focus_handle();

        // 150ms 轮询 TaskHub 快照刷新标题栏任务胶囊（FOUNDATION §4.4）
        let task_poller = cx.spawn(async move |this, cx| {
            loop {
                cx.background_executor()
                    .timer(Duration::from_millis(150))
                    .await;
                let keep = this.update(cx, |shell, cx| {
                    let next = cx.global::<AppState>().task_hub.snapshot();
                    if next != shell.cached_tasks {
                        shell.cached_tasks = next;
                        cx.notify();
                    }
                });
                if keep.is_err() {
                    break;
                }
            }
        });

        // 2 秒轮询系统强调色与高对比开关（FOUNDATION §4.6）
        let appearance_poller = cx.spawn(async move |this, cx| {
            loop {
                cx.background_executor().timer(Duration::from_secs(2)).await;
                let keep = this.update(cx, |_shell, cx| {
                    let desired = cx.global::<AppState>().build_tokens();
                    if *cx.tokens() != desired {
                        mt_ui::apply(desired, cx);
                        cx.notify();
                    }
                });
                if keep.is_err() {
                    break;
                }
            }
        });

        let shell_weak = cx.entity().downgrade();
        window.on_window_should_close(cx, move |_window, cx| {
            let Some(shell) = shell_weak.upgrade() else {
                return true;
            };
            let already_closing = shell.read(cx).closing;
            if already_closing {
                return false;
            }
            let (minimize_to_tray, tray_ready, force_exit, hwnd) = {
                let s = cx.global::<AppState>();
                (
                    s.settings.snapshot().minimize_to_tray_on_close(),
                    s.tray.as_ref().is_some_and(|tray| tray.is_available()),
                    s.force_exit.load(std::sync::atomic::Ordering::Acquire),
                    s.main_hwnd.load(std::sync::atomic::Ordering::Acquire),
                )
            };
            if minimize_to_tray && tray_ready && !force_exit && hwnd != 0 {
                mt_platform::hide_window_to_tray(hwnd);
                return false;
            }
            let hub = cx.global::<AppState>().task_hub.clone();
            let timeline = cx.global::<AppState>().timeline.clone();
            let has_tasks = !hub.snapshot().is_empty();
            shell.update(cx, |s, _| s.closing = true);
            let drain = hub.stop();
            timeline.shutdown_decrypt_worker();
            if !has_tasks {
                cx.quit();
                return true;
            }
            cx.spawn(async move |cx| {
                drain.await;
                cx.update(|cx| cx.quit());
            })
            .detach();
            false
        });

        Self {
            active_page: initial_page,
            nav_epoch: 0,
            pages,
            sidebar_open: false,
            hovered_dock: None,
            overlay: OverlayMode::None,
            palette_input,
            toasts: ToastQueue::new(),
            toast_timer: None,
            cached_tasks: Vec::new(),
            focus_handle,
            closing: false,
            _task_poller: task_poller,
            _appearance_poller: appearance_poller,
        }
    }

    pub fn active_page(&self) -> PageId {
        self.active_page
    }

    pub fn sidebar_open(&self) -> bool {
        self.sidebar_open
    }

    pub fn overlay(&self) -> OverlayMode {
        self.overlay
    }

    pub fn current_toast(&self) -> Option<&ToastSpec> {
        self.toasts.current()
    }

    pub fn cached_tasks(&self) -> &[TaskSnapshot] {
        &self.cached_tasks
    }

    pub fn page_slot(&self, page: PageId) -> Option<&PageSlot> {
        self.pages.get(&page)
    }

    pub fn sync_tasks_now(&mut self, cx: &mut Context<Self>) {
        self.cached_tasks = cx.global::<AppState>().task_hub.snapshot();
        cx.notify();
    }

    /// 托盘「退出」或安装器 `ExitForInstall` 触发的强制优雅退出（绕过关闭到托盘）。
    pub fn begin_graceful_exit(&mut self, cx: &mut Context<Self>) {
        if self.closing {
            return;
        }
        self.closing = true;
        let (hub, timeline) = {
            let s = cx.global::<AppState>();
            s.force_exit
                .store(true, std::sync::atomic::Ordering::Release);
            (s.task_hub.clone(), s.timeline.clone())
        };
        let has_tasks = !hub.snapshot().is_empty();
        let drain = hub.stop();
        timeline.shutdown_decrypt_worker();
        if !has_tasks {
            cx.quit();
            return;
        }
        cx.spawn(async move |_, cx| {
            drain.await;
            cx.update(|cx| cx.quit());
        })
        .detach();
    }

    pub fn navigate(
        &mut self,
        target: PageId,
        param: Option<NavParam>,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if cx.global::<AppState>().install_in_progress {
            self.push_toast(
                ToastSpec::new("正在安装更新，暂时无法切换页面", ToastSeverity::Warning),
                cx,
            );
            return;
        }
        if target == self.active_page {
            if let Some(p) = self.pages.get(&target).cloned() {
                p.on_enter(param, window, cx);
            }
            cx.notify();
            return;
        }

        if let Some(prev) = self.pages.get(&self.active_page).cloned() {
            prev.on_leave(cx);
        }

        // 先将焦点收回到外壳，避免旧页卸载后残留孤立焦点导致全局快捷键失效；
        // 新页若有页内键盘快捷键，会在创建或 on_enter 时主动聚焦自身 FocusHandle。
        window.focus(&self.focus_handle, cx);

        let next = self
            .pages
            .entry(target)
            .or_insert_with(|| PageSlot::create(target, window, cx))
            .clone();
        next.on_enter(param, window, cx);

        self.active_page = target;
        self.nav_epoch = self.nav_epoch.wrapping_add(1);
        // 记忆上次访问页（仅在非隔离/可写模式下后台落盘，避免阻塞切页）
        let settings = cx.global::<AppState>().settings.clone();
        let key = target.key().to_string();
        if settings.read_only_error().is_none() {
            cx.background_spawn(async move {
                let mut doc = settings.snapshot();
                if doc.last_page() != key {
                    doc.set_last_page(&key);
                    let _ = settings.commit(doc);
                }
            })
            .detach();
        }
        if f32::from(window.viewport_size().width) < layout::SIDEBAR_OVERLAY_BREAKPOINT {
            self.sidebar_open = false;
        }
        self.overlay = OverlayMode::None;
        cx.notify();
    }

    pub fn toggle_sidebar(&mut self, cx: &mut Context<Self>) {
        self.sidebar_open = !self.sidebar_open;
        if self.sidebar_open {
            self.hovered_dock = None;
        }
        cx.notify();
    }

    pub fn toggle_theme(&mut self, cx: &mut Context<Self>) {
        let next = match cx.global::<AppState>().resolve_effective_scheme() {
            Scheme::Dark => Scheme::Light,
            Scheme::Light | Scheme::HighContrast => Scheme::Dark,
        };
        let mode_str = if next == Scheme::Dark {
            "Dark"
        } else {
            "Light"
        };
        {
            let state = cx.global_mut::<AppState>();
            state.theme_mode = mode_str.to_string();
            state.preferred_scheme = next;
        }
        AppState::apply_appearance(cx);
        let settings = cx.global::<AppState>().settings.clone();
        if settings.read_only_error().is_none() {
            cx.background_spawn(async move {
                let mut doc = settings.snapshot();
                doc.set_theme_mode(mode_str);
                let _ = settings.commit(doc);
            })
            .detach();
        }
        cx.notify();
    }

    pub fn open_palette(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        self.overlay = OverlayMode::Palette;
        self.palette_input
            .update(cx, |input, cx| input.set_value("", window, cx));
        window.focus(&self.palette_input.focus_handle(cx), cx);
        cx.notify();
    }

    pub fn open_shortcuts(&mut self, cx: &mut Context<Self>) {
        self.overlay = OverlayMode::Shortcuts;
        cx.notify();
    }

    pub fn dismiss_overlay(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.overlay != OverlayMode::None {
            self.overlay = OverlayMode::None;
            window.focus(&self.focus_handle, cx);
            cx.notify();
        }
    }

    pub fn push_toast(&mut self, spec: ToastSpec, cx: &mut Context<Self>) {
        let immediate = self.toasts.push(spec);
        if immediate {
            self.arm_toast_timer(cx);
        }
        cx.notify();
    }

    pub fn advance_toast_now(&mut self, cx: &mut Context<Self>) {
        let has_more = self.toasts.advance();
        if has_more {
            self.arm_toast_timer(cx);
        } else {
            self.toast_timer = None;
        }
        cx.notify();
    }

    fn arm_toast_timer(&mut self, cx: &mut Context<Self>) {
        let hold = motion::TOAST_HOLD_DURATION + motion::TOAST_ENTER_DURATION;
        self.toast_timer = Some(cx.spawn(async move |this, cx| {
            cx.background_executor().timer(hold).await;
            let _ = this.update(cx, |shell, cx| {
                shell.advance_toast_now(cx);
            });
        }));
    }

    fn shortcuts_blocked(&self, window: &Window, cx: &App) -> bool {
        if self.palette_input.focus_handle(cx).is_focused(window) {
            return true;
        }
        if let Some(page) = self.pages.get(&self.active_page)
            && page.blocks_shell_shortcuts(cx)
        {
            return true;
        }
        false
    }

    fn trigger_shortcut_page(&mut self, index: usize, window: &mut Window, cx: &mut Context<Self>) {
        if self.shortcuts_blocked(window, cx) {
            return;
        }
        if let Some(target) = page_for_shortcut_index(index) {
            self.navigate(target, None, window, cx);
        }
    }
}

impl Focusable for AppShell {
    fn focus_handle(&self, _: &App) -> FocusHandle {
        self.focus_handle.clone()
    }
}

impl Render for AppShell {
    fn render(&mut self, window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let tokens = *cx.tokens();
        let win_w = f32::from(window.viewport_size().width);
        let overlay_sidebar = win_w < layout::SIDEBAR_OVERLAY_BREAKPOINT;
        let entity = cx.entity().clone();

        let on_select_page = {
            let e = entity.clone();
            Rc::new(move |page: PageId, window: &mut Window, cx: &mut App| {
                e.update(cx, |shell, cx| shell.navigate(page, None, window, cx));
            })
        };
        let on_toggle_sidebar = {
            let e = entity.clone();
            Rc::new(move |_window: &mut Window, cx: &mut App| {
                e.update(cx, |shell, cx| shell.toggle_sidebar(cx));
            })
        };
        let on_hover_dock = {
            let e = entity.clone();
            Rc::new(
                move |hovered: Option<usize>, _window: &mut Window, cx: &mut App| {
                    e.update(cx, |shell, cx| {
                        if shell.hovered_dock != hovered {
                            shell.hovered_dock = hovered;
                            cx.notify();
                        }
                    });
                },
            )
        };
        let on_open_palette = {
            let e = entity.clone();
            Rc::new(move |window: &mut Window, cx: &mut App| {
                e.update(cx, |shell, cx| shell.open_palette(window, cx));
            })
        };
        let on_toggle_theme = {
            let e = entity.clone();
            Rc::new(move |_window: &mut Window, cx: &mut App| {
                e.update(cx, |shell, cx| shell.toggle_theme(cx));
            })
        };
        let on_dismiss_overlay = {
            let e = entity.clone();
            Rc::new(move |window: &mut Window, cx: &mut App| {
                e.update(cx, |shell, cx| shell.dismiss_overlay(window, cx));
            })
        };

        let active_view = self
            .pages
            .get(&self.active_page)
            .cloned()
            .map(PageSlot::into_any_element);
        let current_scheme = tokens.scheme;

        let titlebar = render_titlebar(
            TitleBarProps {
                active_page: self.active_page,
                hovered_dock: self.hovered_dock,
                sidebar_open: self.sidebar_open,
                scheme: current_scheme,
                tasks: self.cached_tasks.clone(),
                on_toggle_sidebar: on_toggle_sidebar.clone(),
                on_select_page: on_select_page.clone(),
                on_hover_dock,
                on_open_palette,
                on_toggle_theme: on_toggle_theme.clone(),
            },
            window,
            cx,
        );

        let content_pane = div()
            .relative()
            .flex_1()
            .min_w_0()
            .h_full()
            .overflow_y_scrollbar()
            .when_some(active_view, |d, view| d.child(view))
            .with_animation(
                (
                    ElementId::Name("PageEnter".into()),
                    self.nav_epoch.to_string(),
                ),
                Animation::new(Duration::from_millis(185))
                    .with_easing(cubic_bezier(0.16, 1.0, 0.3, 1.0)),
                |el, t| el.top(px((1.0 - t) * 5.0)),
            );

        let mut body_row = div().flex().flex_row().items_stretch().size_full();
        if self.sidebar_open && !overlay_sidebar {
            body_row = body_row.child(render_sidebar(
                self.active_page,
                false,
                on_select_page.clone(),
                None,
                window,
                cx,
            ));
        }
        body_row = body_row.child(content_pane);

        let mut root = div()
            .id("MtAppShellRoot")
            .key_context(SHELL_KEY_CONTEXT)
            .track_focus(&self.focus_handle)
            .relative()
            .size_full()
            .bg(tokens.surface.window)
            .text_color(tokens.text.primary)
            .text_size(px(font_size::BODY))
            .on_action(cx.listener(|this, _: &OpenPalette, window, cx| {
                if !this.shortcuts_blocked(window, cx) {
                    this.open_palette(window, cx);
                }
            }))
            .on_action(cx.listener(|this, _: &OpenShortcuts, window, cx| {
                if !this.shortcuts_blocked(window, cx) {
                    this.open_shortcuts(cx);
                }
            }))
            .on_action(cx.listener(|this, _: &DismissOverlay, window, cx| {
                this.dismiss_overlay(window, cx);
            }))
            .on_action(cx.listener(|this, _: &ToggleSidebar, _, cx| {
                this.toggle_sidebar(cx);
            }))
            .on_action(cx.listener(|this, _: &ToggleTheme, _, cx| {
                this.toggle_theme(cx);
            }))
            .on_action(cx.listener(|this, _: &GoShortcut1, window, cx| {
                this.trigger_shortcut_page(0, window, cx);
            }))
            .on_action(cx.listener(|this, _: &GoShortcut2, window, cx| {
                this.trigger_shortcut_page(1, window, cx);
            }))
            .on_action(cx.listener(|this, _: &GoShortcut3, window, cx| {
                this.trigger_shortcut_page(2, window, cx);
            }))
            .on_action(cx.listener(|this, _: &GoShortcut4, window, cx| {
                this.trigger_shortcut_page(3, window, cx);
            }))
            .on_action(cx.listener(|this, _: &GoShortcut5, window, cx| {
                this.trigger_shortcut_page(4, window, cx);
            }))
            .on_action(cx.listener(|this, _: &GoShortcut6, window, cx| {
                this.trigger_shortcut_page(5, window, cx);
            }))
            .on_action(cx.listener(|this, _: &GoShortcut7, window, cx| {
                this.trigger_shortcut_page(6, window, cx);
            }))
            .on_action(cx.listener(|this, _: &GoShortcut8, window, cx| {
                this.trigger_shortcut_page(7, window, cx);
            }))
            .on_action(cx.listener(|this, _: &GoShortcut9, window, cx| {
                this.trigger_shortcut_page(8, window, cx);
            }))
            .on_action(cx.listener(|this, _: &GoShortcut0, window, cx| {
                this.trigger_shortcut_page(9, window, cx);
            }))
            .on_action(cx.listener(|this, _: &GoShortcutMinus, window, cx| {
                this.trigger_shortcut_page(10, window, cx);
            }))
            .child(body_row);

        if self.sidebar_open && overlay_sidebar {
            let dismiss_sidebar = {
                let e = entity.clone();
                Rc::new(move |_window: &mut Window, cx: &mut App| {
                    e.update(cx, |shell, cx| {
                        shell.sidebar_open = false;
                        cx.notify();
                    });
                })
            };
            root = root.child(render_sidebar(
                self.active_page,
                true,
                on_select_page.clone(),
                Some(dismiss_sidebar),
                window,
                cx,
            ));
        }

        // 悬浮顶栏叠在内容之上，内容从间隙透出
        root = root.child(titlebar);

        match self.overlay {
            OverlayMode::Palette => {
                let palette_toggle = {
                    let toggle = on_toggle_theme.clone();
                    let dismiss = on_dismiss_overlay.clone();
                    Rc::new(move |window: &mut Window, cx: &mut App| {
                        toggle(window, cx);
                        dismiss(window, cx);
                    })
                };
                root = root.child(render_command_palette(
                    &self.palette_input,
                    on_select_page,
                    palette_toggle,
                    on_dismiss_overlay,
                    window,
                    cx,
                ));
            }
            OverlayMode::Shortcuts => {
                root = root.child(render_shortcuts_overlay(on_dismiss_overlay, cx));
            }
            OverlayMode::None => {}
        }

        let toast_seq = self.toasts.seq();
        if let Some(current_toast) = self.toasts.current() {
            root = root.child(render_toast_overlay(current_toast, toast_seq, window, cx));
        }

        root
    }
}
