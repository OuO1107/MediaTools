use crate::app_state::AppState;
use crate::pages::split_lut::page::{LutListFilter, ReferenceMediaKind, SplitLutPage};
use crate::pages::split_lut::stage::render_lut_stage;
use crate::pages::{NavParam, PageId};
use gpui_kit::base::{Spring, spring};
use gpui_kit::{
    AnyElement, Context, CursorStyle, ElementId, Focusable as _, FontWeight, InteractiveElement,
    IntoElement, KeyDownEvent, KeyUpEvent, MouseButton, ParentElement as _, Render, Role,
    SharedString, StatefulInteractiveElement, Styled as _, TestSupportExt as _, Window, div,
    prelude::FluentBuilder as _, px,
};
use mt_services::{BUILTIN_SLOG3_LC709, BUILTIN_SLOG3_REC709};
use mt_ui::motion::{STATE_DURATION, apply_button_press};
use mt_ui::tokens::mix_srgb;
use mt_ui::{
    ActiveTokens as _, Badge, BadgeTone, Button, Card, Disclosure, Icon, IconButton, InlineNotice,
    MediaCompareMode, MediaFitMode, NumberField, ProgressLine, ScrollableElement as _, Segmented,
    Select, Slider, Switch, TextField, WidthClass, font_size, radius, space,
};

const STAR_OUTLINE_SVG: &[u8] = br##"<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="#000000" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><polygon points="12 2 15.09 8.26 22 9.27 17 14.14 18.18 21.02 12 17.77 5.82 21.02 7 14.14 2 9.27 8.91 8.26 12 2"/></svg>"##;
const STAR_FILLED_SVG: &[u8] = br##"<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="#000000" stroke="#000000" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><polygon points="12 2 15.09 8.26 22 9.27 17 14.14 18.18 21.02 12 17.77 5.82 21.02 7 14.14 2 9.27 8.91 8.26 12 2"/></svg>"##;

fn favorite_star_button(active: bool, cx: &mut Context<SplitLutPage>) -> AnyElement {
    let tokens = *cx.tokens();
    let reduce_motion = cx.reduce_motion();
    let label: SharedString = if active {
        "取消收藏".into()
    } else {
        "收藏此 LUT".into()
    };
    let icon_color = if active {
        tokens.status.warning
    } else {
        tokens.status.warning.opacity(0.42)
    };
    let icon_data = if active {
        STAR_FILLED_SVG
    } else {
        STAR_OUTLINE_SVG
    };
    let el = div()
        .id("LutFavToggleButton")
        .test_support()
        .role(Role::Button)
        .accessibility_id("LutFavToggleButton")
        .aria_label(label)
        .flex()
        .items_center()
        .justify_center()
        .size(px(28.0))
        .rounded(px(radius::COMPACT))
        .bg(tokens.control.button.to_background())
        .border_1()
        .border_color(tokens.border.strong)
        .cursor(CursorStyle::PointingHand)
        .hover(move |s| s.bg(tokens.control.button_hover.to_background()))
        .on_click(cx.listener(|this, _, _, cx| this.toggle_favorite_active(cx)))
        .child(mt_ui::svg_data_element(icon_data, 14.0, icon_color));
    apply_button_press(
        el,
        tokens.control.button_pressed.to_background(),
        true,
        false,
        reduce_motion,
    )
    .into_any_element()
}

impl Render for SplitLutPage {
    fn render(&mut self, window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let tokens = *cx.tokens();
        let reduce_motion = cx.reduce_motion();
        let hovered_mode = self.hovered_mode.clone();
        let hovered_capsule = self.hovered_capsule;
        let state_policy = Spring::new(STATE_DURATION)
            .with_damping(1.0)
            .with_epsilon(0.005);
        let active_title = self
            .active_lut
            .as_ref()
            .map(|l| format!("{} ({}³)", l.title, l.size))
            .unwrap_or_else(|| "未选择 LUT".to_string());
        let active_is_fav = self
            .active_lut
            .as_ref()
            .is_some_and(|l| self.favorite_luts.contains(&l.path));
        let active_is_builtin_slog3 = self.is_active_builtin_slog3();

        let header_actions = div()
            .flex()
            .flex_row()
            .flex_wrap()
            .items_center()
            .gap(px(space::SM))
            .child(
                IconButton::new("LutPrevCubeButton", Icon::ChevronLeft, "上一份 LUT")
                    .on_click(cx.listener(|this, _, window, cx| this.step_lut(-1, window, cx))),
            )
            .child(
                Button::new("LutSwitcherButton", active_title)
                    .secondary()
                    .icon(Icon::Lut)
                    .on_click(cx.listener(|this, _, _, cx| {
                        this.switcher_open = !this.switcher_open;
                        cx.notify();
                    })),
            )
            .child(
                IconButton::new("LutNextCubeButton", Icon::ChevronRight, "下一份 LUT")
                    .on_click(cx.listener(|this, _, window, cx| this.step_lut(1, window, cx))),
            )
            .child(favorite_star_button(active_is_fav, cx))
            .child(
                Button::new("LutPickLutButton", "打开 .cube")
                    .compact()
                    .icon(Icon::FilePlus)
                    .on_click(cx.listener(|this, _, window, cx| this.pick_lut_file(window, cx))),
            )
            .child(
                Button::new("LutPickFolderButton", "LUT 目录")
                    .compact()
                    .icon(Icon::Folder)
                    .on_click(cx.listener(|this, _, _, cx| this.pick_lut_folder(cx))),
            )
            .child(
                Button::new("LutPickImageButton", "加载参考图/视频")
                    .primary()
                    .icon(Icon::Film)
                    .on_click(cx.listener(|this, _, window, cx| {
                        this.pick_reference_media(window, cx);
                    })),
            );

        // 顶部 LUT 切换抽屉（按需展开）
        let switcher_card = if self.switcher_open {
            let entries = self.filtered_lut_entries();
            let filter_idx = match self.list_filter {
                LutListFilter::All => 0,
                LutListFilter::Favorites => 1,
                LutListFilter::BuiltIn => 2,
            };
            let active_path = self.active_lut.as_ref().map(|l| l.path.clone());

            let mut list_col = div()
                .max_h(px(210.0))
                .overflow_y_scrollbar()
                .flex()
                .flex_col()
                .gap(px(4.0));

            for (idx, entry) in entries.into_iter().take(120).enumerate() {
                let is_sel = active_path.as_deref() == Some(entry.path.as_str());
                let is_fav = self.favorite_luts.contains(&entry.path);
                let p_click = entry.path.clone();
                let label = format!("{}  ({}³)", entry.name, entry.grid_size);
                list_col = list_col.child(
                    div()
                        .id(("lut-entry", idx))
                        .px(px(10.0))
                        .py(px(6.0))
                        .rounded(px(radius::CONTROL))
                        .bg(if is_sel {
                            tokens.accent.subtle
                        } else {
                            tokens.surface.inset
                        })
                        .border_1()
                        .border_color(if is_sel {
                            tokens.accent.base
                        } else {
                            tokens.border.subtle
                        })
                        .flex()
                        .flex_row()
                        .items_center()
                        .justify_between()
                        .cursor_pointer()
                        .on_click(cx.listener(move |this, _, window, cx| {
                            this.load_lut_path(p_click.clone(), window, cx);
                            this.switcher_open = false;
                            cx.notify();
                        }))
                        .child(
                            div()
                                .truncate()
                                .text_size(px(font_size::BODY))
                                .text_color(tokens.text.primary)
                                .child(label),
                        )
                        .when(is_fav, |d| d.child(Badge::new("收藏", BadgeTone::Accent))),
                );
            }

            Some(
                Card::new().child(
                    div()
                        .flex()
                        .flex_col()
                        .gap(px(space::SM))
                        .child(
                            div()
                                .flex()
                                .flex_row()
                                .flex_wrap()
                                .items_center()
                                .gap(px(space::SM))
                                .child(
                                    div().w(px(220.0)).child(TextField::new(
                                        "LutSearchBox",
                                        &self.lut_search_input,
                                    )),
                                )
                                .child(
                                    Segmented::new(
                                        "LutFilterSegmented",
                                        ["全部", "收藏", "内置"],
                                        filter_idx,
                                    )
                                    .on_change(cx.listener(
                                        |this, idx: &usize, _, cx| {
                                            this.list_filter = match *idx {
                                                1 => LutListFilter::Favorites,
                                                2 => LutListFilter::BuiltIn,
                                                _ => LutListFilter::All,
                                            };
                                            cx.notify();
                                        },
                                    )),
                                )
                                .child(
                                    Button::new("LutBuiltInSlog3709Button", "S-Log3 → 709")
                                        .compact()
                                        .on_click(cx.listener(|this, _, window, cx| {
                                            this.load_builtin_lut(
                                                BUILTIN_SLOG3_REC709.to_string(),
                                                window,
                                                cx,
                                            );
                                        })),
                                )
                                .child(
                                    Button::new("LutBuiltInSlog3Lc709Button", "S-Log3 → LC-709")
                                        .compact()
                                        .on_click(cx.listener(|this, _, window, cx| {
                                            this.load_builtin_lut(
                                                BUILTIN_SLOG3_LC709.to_string(),
                                                window,
                                                cx,
                                            );
                                        })),
                                ),
                        )
                        .child(list_col),
                ),
            )
        } else {
            None
        };

        // 舞台工具栏（对比模式 / 按住看原图 / Fit·1:1 / 前置 S-Log3 还原 / 渲染引擎读数）
        let compare_idx = match self.compare_mode {
            MediaCompareMode::Wipe => 0,
            MediaCompareMode::SideBySide => 1,
            MediaCompareMode::ResultOnly => 2,
            MediaCompareMode::OriginalOnly => 3,
        };
        let render_readout = if self.last_render_ms > 0.0 {
            format!("{} · {:.1} ms", self.backend_label, self.last_render_ms)
        } else {
            self.backend_label.clone()
        };

        let stage_toolbar = div()
            .flex()
            .flex_row()
            .flex_wrap()
            .items_center()
            .justify_between()
            .gap(px(space::SM))
            .child(
                div()
                    .flex()
                    .flex_row()
                    .flex_wrap()
                    .items_center()
                    .gap(px(space::SM))
                    .child(
                        Segmented::new(
                            "LutCompareSegmented",
                            ["滑动分屏", "左右并排", "仅结果", "仅原图"],
                            compare_idx,
                        )
                        .on_change(cx.listener(
                            |this, idx: &usize, _, cx| {
                                this.compare_mode = match *idx {
                                    1 => MediaCompareMode::SideBySide,
                                    2 => MediaCompareMode::ResultOnly,
                                    3 => MediaCompareMode::OriginalOnly,
                                    _ => MediaCompareMode::Wipe,
                                };
                                cx.notify();
                            },
                        )),
                    )
                    .child(
                        Button::new(
                            "LutHoldOriginalButton",
                            if self.holding_original {
                                "松开恢复效果"
                            } else {
                                "按住看原图 (H)"
                            },
                        )
                        .compact()
                        .icon(if self.holding_original {
                            Icon::Eye
                        } else {
                            Icon::EyeOff
                        })
                        .on_click(cx.listener(|this, _, _, cx| {
                            this.holding_original = !this.holding_original;
                            cx.notify();
                        })),
                    )
                    .child(
                        Button::new(
                            "LutZoomToggleButton",
                            match self.fit_mode {
                                MediaFitMode::Fit => "适应画布",
                                MediaFitMode::ActualSize => "1:1 像素",
                            },
                        )
                        .compact()
                        .icon(Icon::Maximize)
                        .on_click(cx.listener(|this, _, _, cx| {
                            this.toggle_fit_mode();
                            cx.notify();
                        })),
                    )
                    .child(Badge::new(
                        format!("{}%", (self.zoom * 100.0).round() as i32),
                        BadgeTone::Neutral,
                    )),
            )
            .child(
                div()
                    .flex()
                    .flex_row()
                    .items_center()
                    .gap(px(space::SM))
                    .child(
                        Switch::new(
                            "LutSlog3BaseToggle",
                            self.params.slog3_base,
                            "前置 S-Log3 还原",
                        )
                        .disabled(active_is_builtin_slog3)
                        .on_change(cx.listener(
                            |this, checked: &bool, window, cx| {
                                this.set_slog3_base(*checked, window, cx);
                            },
                        )),
                    )
                    .child(Badge::new(
                        render_readout,
                        if self.fallback_reason.is_some() {
                            BadgeTone::Warning
                        } else {
                            BadgeTone::Accent
                        },
                    )),
            );

        // 媒体对比舞台（页内自绘：确定高度 + 光标锚点缩放 + 分屏拖拽，避免共享舞台塌缩白屏）
        let stage_box = div()
            .flex_1()
            .min_h(px(320.0))
            .w_full()
            .flex()
            .flex_col()
            .child(render_lut_stage(
                self.original_image.clone(),
                self.preview_image.clone(),
                self.frame_size,
                self.compare_mode,
                self.fit_mode,
                self.holding_original,
                self.split_ratio,
                self.zoom,
                self.pan_x,
                self.pan_y,
                window,
                cx,
            ));

        // 视频播放控制条（严格 D4：仅 libmpv 实时播放；缺失时只展示设置引导按钮）
        let video_bar = match self.media_kind {
            ReferenceMediaKind::VideoLiveMpv => {
                let dur = self.video_duration_ms.max(1) as f64;
                let pos = self
                    .video_position_ms
                    .clamp(0, self.video_duration_ms.max(0)) as f64;
                let tc_text = format!(
                    "{} / {}",
                    Self::format_timecode(self.video_position_ms),
                    Self::format_timecode(self.video_duration_ms)
                );
                Some(
                    Card::new().child(
                        div()
                            .id("LutVideoPlayer")
                            .flex()
                            .flex_row()
                            .items_center()
                            .gap(px(space::SM))
                            .child(
                                IconButton::new(
                                    "LutPreviousFrameButton",
                                    Icon::SkipBack,
                                    "上一帧 (←)",
                                )
                                .on_click(cx.listener(
                                    |this, _, window, cx| {
                                        this.step_video_frame(-1, window, cx);
                                    },
                                )),
                            )
                            .child(
                                IconButton::new(
                                    "LutPlayPauseButton",
                                    if self.is_playing {
                                        Icon::Pause
                                    } else {
                                        Icon::Play
                                    },
                                    if self.is_playing {
                                        "暂停 (Space)"
                                    } else {
                                        "播放 (Space)"
                                    },
                                )
                                .on_click(cx.listener(
                                    |this, _, window, cx| {
                                        this.toggle_play_pause(window, cx);
                                    },
                                )),
                            )
                            .child(
                                IconButton::new(
                                    "LutNextFrameButton",
                                    Icon::SkipForward,
                                    "下一帧 (→)",
                                )
                                .on_click(cx.listener(
                                    |this, _, window, cx| {
                                        this.step_video_frame(1, window, cx);
                                    },
                                )),
                            )
                            .child(
                                div().flex_1().child(
                                    Slider::new("LutPositionSlider", pos, 0.0, dur)
                                        .step(40.0)
                                        .on_change(cx.listener(|this, val: &f64, window, cx| {
                                            this.seek_video_ms(val.round() as i64, window, cx);
                                        })),
                                ),
                            )
                            .child(
                                div()
                                    .text_size(px(font_size::CAPTION))
                                    .text_color(tokens.text.secondary)
                                    .child(tc_text),
                            )
                            .child(
                                IconButton::new("LutRefreshButton", Icon::RefreshCw, "重绘当前帧")
                                    .on_click(cx.listener(|this, _, window, cx| {
                                        this.refresh_video_frame(window, cx);
                                    })),
                            ),
                    ),
                )
            }
            ReferenceMediaKind::VideoStaticNoMpv => Some(
                Card::new().child(
                    div()
                        .flex()
                        .flex_row()
                        .items_center()
                        .justify_between()
                        .gap(px(space::SM))
                        .child(
                            div()
                                .text_size(px(font_size::CAPTION))
                                .text_color(tokens.text.secondary)
                                .child("当前仅支持静帧预览。安装 libmpv 后即可播放视频。"),
                        )
                        .child(
                            Button::new("LutGoSettingsButton", "前往设置下载 libmpv")
                                .secondary()
                                .icon(Icon::Download)
                                .on_click(|_, window, cx| {
                                    AppState::navigate(
                                        PageId::Settings,
                                        Some(NavParam::Section("tools".into())),
                                        window,
                                        cx,
                                    );
                                }),
                        ),
                ),
            ),
            _ => None,
        };

        // 实时亮度/色彩变化示波条（compute_delta_scope）
        let scope_card = self.delta_scope.as_ref().map(|sc| {
            let luma_w = (sc.delta_luma_pct.clamp(0.0, 100.0) * 1.4).max(2.0);
            let chroma_w = (sc.delta_chroma_pct.clamp(0.0, 100.0) * 1.4).max(2.0);
            Card::new().child(
                div()
                    .flex()
                    .flex_row()
                    .flex_wrap()
                    .items_center()
                    .justify_between()
                    .gap(px(space::MD))
                    .child(
                        div()
                            .flex()
                            .flex_row()
                            .items_center()
                            .gap(px(space::MD))
                            .child(
                                div()
                                    .flex()
                                    .flex_row()
                                    .items_center()
                                    .gap(px(6.0))
                                    .child(
                                        div()
                                            .text_size(px(font_size::CAPTION))
                                            .text_color(tokens.text.secondary)
                                            .child(format!("ΔY 亮度 {:.1}%", sc.delta_luma_pct)),
                                    )
                                    .child(
                                        div()
                                            .w(px(140.0))
                                            .h(px(6.0))
                                            .rounded_full()
                                            .bg(tokens.surface.recessed)
                                            .overflow_hidden()
                                            .child(
                                                div().w(px(luma_w)).h_full().bg(tokens.scope.luma),
                                            ),
                                    ),
                            )
                            .child(
                                div()
                                    .flex()
                                    .flex_row()
                                    .items_center()
                                    .gap(px(6.0))
                                    .child(
                                        div()
                                            .text_size(px(font_size::CAPTION))
                                            .text_color(tokens.text.secondary)
                                            .child(format!("ΔC 色彩 {:.1}%", sc.delta_chroma_pct)),
                                    )
                                    .child(
                                        div()
                                            .w(px(140.0))
                                            .h(px(6.0))
                                            .rounded_full()
                                            .bg(tokens.surface.recessed)
                                            .overflow_hidden()
                                            .child(
                                                div()
                                                    .w(px(chroma_w))
                                                    .h_full()
                                                    .bg(tokens.scope.chroma),
                                            ),
                                    ),
                            ),
                    )
                    .child(Badge::new(sc.summary.clone(), BadgeTone::Neutral)),
            )
        });

        // 右侧参数与导出控制面板
        let is_original_mode = self.params.mode == "original";
        let color_enabled = !is_original_mode && self.params.mode != "light";
        let light_enabled = !is_original_mode && self.params.mode != "color";
        let mode_card = |window: &mut Window,
                         cx: &mut Context<Self>,
                         mode: &'static str,
                         idx: usize,
                         title: &'static str,
                         desc: &'static str| {
            let selected = self.params.mode == mode;
            let hovered = hovered_mode.as_deref() == Some(mode);
            let hover_t = spring(
                (
                    ElementId::Name(format!("LutMode-{mode}-hover-bg").into()),
                    "hover-color",
                ),
                if hovered { 1.0f32 } else { 0.0f32 },
                if reduce_motion {
                    state_policy.with_travel(false)
                } else {
                    state_policy
                },
                window,
                cx,
            );
            let base_bg = if selected {
                tokens.accent.subtle
            } else {
                tokens.surface.inset
            };
            let bg = mix_srgb(base_bg, tokens.surface.recessed, hover_t * 0.9);
            let base_border = if selected {
                tokens.accent.base
            } else {
                tokens.border.normal
            };
            let border = mix_srgb(base_border, tokens.accent.border, hover_t * 0.65);
            div()
                .id(format!("LutMode-{mode}"))
                .test_support()
                .role(Role::Button)
                .accessibility_id(format!("LutModeSegmented-{idx}"))
                .aria_label(title)
                .flex()
                .flex_col()
                .gap(px(2.0))
                .flex_1()
                .min_w_0()
                .p(px(10.0))
                .rounded(px(radius::CONTROL))
                .border_1()
                .border_color(border)
                .bg(bg)
                .cursor(CursorStyle::PointingHand)
                .on_hover(cx.listener(move |this, hovered: &bool, _, cx| {
                    this.set_hovered_mode(if *hovered { Some(mode) } else { None }, cx);
                }))
                .on_click(cx.listener(move |this, _, window, cx| {
                    this.set_mode(mode, window, cx);
                }))
                .child(
                    div()
                        .text_size(px(13.0))
                        .font_weight(FontWeight::SEMIBOLD)
                        .text_color(tokens.text.primary)
                        .child(title),
                )
                .child(
                    div()
                        .text_size(px(11.0))
                        .text_color(tokens.text.secondary)
                        .child(desc),
                )
        };
        let mode_grid = div()
            .id("LutModeSegmented")
            .test_support()
            .accessibility_id("LutModeSegmented")
            .flex()
            .flex_col()
            .gap(px(7.0))
            .child(
                div()
                    .flex()
                    .flex_row()
                    .gap(px(7.0))
                    .child(mode_card(
                        window,
                        cx,
                        "color",
                        0,
                        "保留色彩",
                        "保持原片明暗",
                    ))
                    .child(mode_card(
                        window,
                        cx,
                        "light",
                        1,
                        "保留明暗",
                        "保持原片色彩",
                    )),
            )
            .child(
                div()
                    .flex()
                    .flex_row()
                    .gap(px(7.0))
                    .child(mode_card(
                        window,
                        cx,
                        "rebuild",
                        2,
                        "色彩明暗混合",
                        "分别调节色彩与明暗比例",
                    ))
                    .child(mode_card(
                        window,
                        cx,
                        "original",
                        3,
                        "原始效果",
                        "直接套用原 LUT",
                    )),
            );

        let capsule = |window: &mut Window,
                       cx: &mut Context<Self>,
                       idx: u8,
                       field: AnyElement|
         -> AnyElement {
            let hovered = hovered_capsule == Some(idx);
            let hover_t = spring(
                (
                    ElementId::Name(format!("LutCapsuleHover-{idx}").into()),
                    "hover-color",
                ),
                if hovered { 1.0f32 } else { 0.0f32 },
                if reduce_motion {
                    state_policy.with_travel(false)
                } else {
                    state_policy
                },
                window,
                cx,
            );
            div()
                .id(ElementId::Name(format!("LutCapsule-{idx}").into()))
                .relative()
                .rounded(px(radius::CONTROL))
                .p(px(2.0))
                .bg(tokens.accent.base.opacity(0.13 * hover_t))
                .on_hover(cx.listener(move |this, hovered: &bool, _, cx| {
                    this.set_hovered_capsule(if *hovered { Some(idx) } else { None }, cx);
                }))
                .child(field)
                .into_any_element()
        };

        let controls_panel = div()
            .id("LutControlsPanel")
            .test_support()
            .accessibility_id("LutControlsPanel")
            .flex()
            .flex_col()
            .gap(px(space::MD))
            .child(
                Card::new().child(
                    div()
                        .flex()
                        .flex_col()
                        .gap(px(space::MD))
                        .child(
                            div()
                                .flex()
                                .flex_row()
                                .items_center()
                                .justify_between()
                                .child(
                                    div()
                                        .text_size(px(font_size::CARD_TITLE))
                                        .font_weight(FontWeight::SEMIBOLD)
                                        .child("分离参数"),
                                )
                                .child(
                                    Button::new("LutResetButton", "复位")
                                        .ghost()
                                        .icon(Icon::RotateCcw)
                                        .on_click(cx.listener(|this, _, window, cx| {
                                            this.reset_params(window, cx);
                                        })),
                                ),
                        )
                        .child(mode_grid)
                        .child(
                            div()
                                .flex()
                                .flex_col()
                                .gap(px(6.0))
                                .child(
                                    div()
                                        .flex()
                                        .flex_row()
                                        .items_center()
                                        .justify_between()
                                        .child(
                                            div()
                                                .text_size(px(font_size::BODY))
                                                .text_color(tokens.text.secondary)
                                                .child("色彩强度"),
                                        )
                                        .child({
                                            let field = NumberField::new(
                                                "LutColorEditor",
                                                self.params.color_strength as f64,
                                                0.0,
                                                200.0,
                                                5.0,
                                            )
                                            .unit("%")
                                            .disabled(!color_enabled)
                                            .on_change(cx.listener(|this, v: &f64, window, cx| {
                                                this.set_color_strength(
                                                    v.round() as i32,
                                                    window,
                                                    cx,
                                                );
                                            }))
                                            .into_any_element();
                                            capsule(window, cx, 0, field)
                                        }),
                                )
                                .child(
                                    Slider::new(
                                        "LutColorSlider",
                                        self.params.color_strength as f64,
                                        0.0,
                                        200.0,
                                    )
                                    .step(1.0)
                                    .disabled(!color_enabled)
                                    .on_change(cx.listener(
                                        |this, v: &f64, window, cx| {
                                            this.set_color_strength(v.round() as i32, window, cx);
                                        },
                                    )),
                                ),
                        )
                        .child(
                            div()
                                .flex()
                                .flex_col()
                                .gap(px(6.0))
                                .child(
                                    div()
                                        .flex()
                                        .flex_row()
                                        .items_center()
                                        .justify_between()
                                        .child(
                                            div()
                                                .text_size(px(font_size::BODY))
                                                .text_color(tokens.text.secondary)
                                                .child("光影强度"),
                                        )
                                        .child({
                                            let field = NumberField::new(
                                                "LutLightEditor",
                                                self.params.light_strength as f64,
                                                0.0,
                                                200.0,
                                                5.0,
                                            )
                                            .unit("%")
                                            .disabled(!light_enabled)
                                            .on_change(cx.listener(|this, v: &f64, window, cx| {
                                                this.set_light_strength(
                                                    v.round() as i32,
                                                    window,
                                                    cx,
                                                );
                                            }))
                                            .into_any_element();
                                            capsule(window, cx, 1, field)
                                        }),
                                )
                                .child(
                                    Slider::new(
                                        "LutLightSlider",
                                        self.params.light_strength as f64,
                                        0.0,
                                        200.0,
                                    )
                                    .step(1.0)
                                    .disabled(!light_enabled)
                                    .on_change(cx.listener(
                                        |this, v: &f64, window, cx| {
                                            this.set_light_strength(v.round() as i32, window, cx);
                                        },
                                    )),
                                ),
                        )
                        .child(
                            div()
                                .flex()
                                .flex_col()
                                .gap(px(6.0))
                                .child(
                                    div()
                                        .flex()
                                        .flex_row()
                                        .items_center()
                                        .justify_between()
                                        .child(
                                            div()
                                                .text_size(px(font_size::BODY))
                                                .text_color(tokens.text.secondary)
                                                .child("极值与肤色保护"),
                                        )
                                        .child({
                                            let field = NumberField::new(
                                                "LutProtectEditor",
                                                self.params.protect as f64,
                                                0.0,
                                                100.0,
                                                5.0,
                                            )
                                            .unit("%")
                                            .disabled(is_original_mode)
                                            .on_change(cx.listener(|this, v: &f64, window, cx| {
                                                this.set_protect(v.round() as i32, window, cx);
                                            }))
                                            .into_any_element();
                                            capsule(window, cx, 2, field)
                                        }),
                                )
                                .child(
                                    Slider::new(
                                        "LutProtectSlider",
                                        self.params.protect as f64,
                                        0.0,
                                        100.0,
                                    )
                                    .step(1.0)
                                    .disabled(is_original_mode)
                                    .on_change(cx.listener(
                                        |this, v: &f64, window, cx| {
                                            this.set_protect(v.round() as i32, window, cx);
                                        },
                                    )),
                                ),
                        )
                        .child(
                            Switch::new(
                                "LutSlogBox",
                                self.params.slog_conservative,
                                "S-Log 保守色域保护",
                            )
                            .disabled(is_original_mode)
                            .on_change(cx.listener(
                                |this, v: &bool, window, cx| {
                                    this.set_slog_conservative(*v, window, cx);
                                },
                            )),
                        ),
                ),
            )
            .child(
                Card::new().child(
                    div()
                        .flex()
                        .flex_col()
                        .gap(px(space::MD))
                        .child(
                            div()
                                .flex()
                                .flex_row()
                                .items_center()
                                .justify_between()
                                .child(
                                    div()
                                        .text_size(px(font_size::CARD_TITLE))
                                        .font_weight(FontWeight::SEMIBOLD)
                                        .child("高精度 .cube 导出"),
                                )
                                .child(Badge::new(self.export_spec_summary(), BadgeTone::Neutral)),
                        )
                        .child(
                            Disclosure::new(
                                "LutDetailsButton",
                                "网格尺寸与精度选项",
                                self.details_open,
                            )
                            .on_toggle(cx.listener(|this, open: &bool, _, cx| {
                                this.details_open = *open;
                                cx.notify();
                            }))
                            .child(
                                div()
                                    .flex()
                                    .flex_col()
                                    .gap(px(space::SM))
                                    .child(Select::new(
                                        "LutExportSizeBox",
                                        &self.export_size_select,
                                    ))
                                    .when(self.export_size_index == 4, |d| {
                                        d.child(
                                            NumberField::new(
                                                "LutExportCustomSizeBox",
                                                self.export_custom_size,
                                                2.0,
                                                129.0,
                                                1.0,
                                            )
                                            .unit(" 格")
                                            .on_change(cx.listener(|this, v: &f64, _, cx| {
                                                this.export_custom_size = *v;
                                                cx.notify();
                                            })),
                                        )
                                    })
                                    .child(Select::new(
                                        "LutExportInterpolationBox",
                                        &self.export_interp_select,
                                    ))
                                    .child(
                                        Segmented::new(
                                            "LutExportPrecisionSegmented",
                                            ["6 位小数", "9 位小数", "15 位小数"],
                                            match self.export_precision {
                                                9 => 1,
                                                15 => 2,
                                                _ => 0,
                                            },
                                        )
                                        .on_change(
                                            cx.listener(|this, idx: &usize, _, cx| {
                                                this.export_precision = match *idx {
                                                    1 => 9,
                                                    2 => 15,
                                                    _ => 6,
                                                };
                                                cx.notify();
                                            }),
                                        ),
                                    ),
                            ),
                        )
                        .when(self.is_exporting, |d| {
                            d.child(ProgressLine::new(
                                "LutOperationProgress",
                                self.export_progress,
                            ))
                        })
                        .child(
                            div()
                                .flex()
                                .flex_row()
                                .flex_wrap()
                                .gap(px(space::SM))
                                .child(
                                    Button::new("LutExportButton", "导出当前 .cube")
                                        .cta()
                                        .icon(Icon::Download)
                                        .busy(self.is_exporting)
                                        .disabled(self.active_lut.is_none())
                                        .on_click(cx.listener(|this, _, window, cx| {
                                            this.export_current_cube(window, cx);
                                        })),
                                )
                                .child(
                                    Button::new("LutExportAllButton", "导出全套 4 份")
                                        .secondary()
                                        .disabled(self.active_lut.is_none() || self.is_exporting)
                                        .on_click(cx.listener(|this, _, window, cx| {
                                            this.export_all_four_cubes(window, cx);
                                        })),
                                )
                                .when(self.is_exporting, |d| {
                                    d.child(
                                        Button::new("LutCancelButton", "取消").danger().on_click(
                                            cx.listener(|this, _, _, cx| {
                                                this.cancel_export(cx);
                                            }),
                                        ),
                                    )
                                })
                                .when(self.last_output_dir.is_some(), |d| {
                                    d.child(
                                        Button::new("LutOpenOutputButton", "打开输出目录")
                                            .compact()
                                            .icon(Icon::ExternalLink)
                                            .on_click(cx.listener(|this, _, _, cx| {
                                                this.open_last_output_dir(cx);
                                            })),
                                    )
                                }),
                        ),
                ),
            );

        let notice_el = self
            .status_notice
            .as_ref()
            .map(|(sev, title, msg)| InlineNotice::new(*sev, title.clone(), msg.clone()));

        let viewport_w = f32::from(window.viewport_size().width);
        let viewport_h = f32::from(window.viewport_size().height);
        let width_class = WidthClass::from_width(viewport_w);
        let pad = PageId::Lut.insets().resolve(viewport_w);

        let left_stage_col = div()
            .flex_1()
            .min_w(px(360.0))
            .flex()
            .flex_col()
            .gap(px(space::SM))
            .child(stage_toolbar)
            .child(stage_box)
            .when_some(video_bar, |d, vb| d.child(vb))
            .when_some(scope_card, |d, sc| d.child(sc));

        let workspace: AnyElement = if width_class == WidthClass::Wide {
            div()
                .flex_1()
                .min_h_0()
                .w_full()
                .flex()
                .flex_row()
                .items_stretch()
                .gap(px(14.0))
                .child(left_stage_col.h_full().min_h_0())
                .child(
                    div()
                        .id("LutControlsScroll")
                        .w(px(344.0))
                        .flex_shrink_0()
                        .h_full()
                        .min_h_0()
                        .overflow_y_scrollbar()
                        .child(controls_panel),
                )
                .into_any_element()
        } else {
            div()
                .id("LutStackedScroll")
                .flex_1()
                .min_h_0()
                .w_full()
                .overflow_y_scrollbar()
                .child(
                    div()
                        .flex()
                        .flex_col()
                        .gap(px(space::MD))
                        .child(left_stage_col)
                        .child(controls_panel),
                )
                .into_any_element()
        };

        let header = div()
            .id("LutHeader")
            .test_support()
            .accessibility_id("LutHeader")
            .flex()
            .flex_col()
            .flex_shrink_0()
            .w_full()
            .gap(px(8.0))
            .child(
                div()
                    .flex()
                    .flex_row()
                    .items_center()
                    .gap(px(space::SM))
                    .child(
                        div()
                            .text_size(px(font_size::TITLE))
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(tokens.text.primary)
                            .whitespace_nowrap()
                            .child("分离 LUT"),
                    )
                    .child(Badge::new(
                        if self.mpv_available {
                            "libmpv + D3D11 GPU"
                        } else {
                            "静图 / D3D11 GPU"
                        },
                        BadgeTone::Accent,
                    )),
            )
            .child(
                div()
                    .text_size(px(font_size::CAPTION))
                    .text_color(tokens.text.tertiary)
                    .whitespace_nowrap()
                    .child("把 3D LUT 拆分为独立色彩与光影层，D3D11 GPU 实时对照并高精度回检导出 .cube"),
            )
            .child(
                div()
                    .w_full()
                    .flex()
                    .flex_row()
                    .flex_wrap()
                    .items_center()
                    .justify_end()
                    .gap(px(space::SM))
                    .child(header_actions),
            );

        let switcher_overlay = switcher_card.map(|sw| {
            div()
                .absolute()
                .top(px(pad.top + 104.0))
                .right(px(pad.right))
                .w(px(520.0))
                .occlude()
                .child(sw)
        });

        let focus_handle = self.focus_handle.clone();
        div()
            .id("LutPage")
            .test_support()
            .accessibility_id("LutPage")
            .track_focus(&focus_handle)
            .relative()
            .w_full()
            // L2/L3：页面高度锁死为视口高度，外层内容区不再产生整页滚动；
            // 标题固定，滚轮只作用于画布缩放或右侧参数列自身。
            .h(px(viewport_h))
            .overflow_hidden()
            .flex()
            .flex_col()
            .pl(px(pad.left))
            .pr(px(pad.right))
            .pt(px(pad.top))
            .pb(px(pad.bottom))
            .gap(px(12.0))
            .on_mouse_down(
                MouseButton::Left,
                cx.listener(|this, _, window, cx| {
                    if !this.lut_search_input.focus_handle(cx).is_focused(window) {
                        window.focus(&this.focus_handle, cx);
                    }
                }),
            )
            .on_key_down(cx.listener(|this, ev: &KeyDownEvent, window, cx| {
                this.handle_key_down(ev, window, cx);
            }))
            .on_key_up(cx.listener(|this, ev: &KeyUpEvent, window, cx| {
                this.handle_key_up(ev, window, cx);
            }))
            .child(header)
            .when_some(notice_el, |d, n| d.child(n))
            .child(workspace)
            .when_some(switcher_overlay, |d, sw| d.child(sw))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn favorite_star_svg_payloads_are_valid_xml_and_distinct() {
        for (name, data) in [("outline", STAR_OUTLINE_SVG), ("filled", STAR_FILLED_SVG)] {
            let text = std::str::from_utf8(data).expect("SVG 应为 UTF-8");
            assert!(
                text.starts_with("<svg xmlns=\"http://www.w3.org/2000/svg\""),
                "{name} SVG 属性引号不得被转义：{text}"
            );
            assert!(!text.contains("\\\""), "{name} SVG 不应含转义引号");
            assert!(
                text.contains("<polygon points=\""),
                "{name} SVG 应包含星形多边形"
            );
            assert!(text.ends_with("</svg>"), "{name} SVG 应闭合");
        }
        assert_ne!(
            STAR_OUTLINE_SVG, STAR_FILLED_SVG,
            "收藏与未收藏星标应可区分（描边 vs 填充）"
        );
    }
}
