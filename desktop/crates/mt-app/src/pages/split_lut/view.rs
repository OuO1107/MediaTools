use crate::app_state::AppState;
use crate::pages::split_lut::page::{LutListFilter, ReferenceMediaKind, SplitLutPage};
use crate::pages::{NavParam, PageId};
use gpui_kit::{
    Context, CursorStyle, Focusable as _, FontWeight, InteractiveElement, IntoElement,
    KeyDownEvent, KeyUpEvent, MouseButton, ParentElement as _, Render, Role,
    StatefulInteractiveElement, Styled as _, TestSupportExt as _, Window, div,
    prelude::FluentBuilder as _, px,
};
use mt_services::{BUILTIN_SLOG3_LC709, BUILTIN_SLOG3_REC709};
use mt_ui::{
    ActiveTokens as _, Badge, BadgeTone, Button, Card, Disclosure, EmptyState, Icon, IconButton,
    InlineNotice, MediaCompareMode, MediaFitMode, MediaStage, NumberField, PageScaffold,
    ProgressLine, ScrollableElement as _, Segmented, Select, Slider, Switch, TextField, WidthClass,
    font_size, radius, space,
};
use std::path::PathBuf;

impl Render for SplitLutPage {
    fn render(&mut self, _window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let tokens = *cx.tokens();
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
            .child(
                IconButton::new(
                    "LutFavToggleButton",
                    Icon::Star,
                    if active_is_fav {
                        "取消收藏"
                    } else {
                        "收藏此 LUT"
                    },
                )
                .on_click(cx.listener(|this, _, _, cx| this.toggle_favorite_active(cx))),
            )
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
                            this.fit_mode = match this.fit_mode {
                                MediaFitMode::Fit => MediaFitMode::ActualSize,
                                MediaFitMode::ActualSize => MediaFitMode::Fit,
                            };
                            cx.notify();
                        })),
                    ),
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

        // 媒体对比舞台（MediaStage）
        let stage_box = div()
            .flex_1()
            .min_h(px(320.0))
            .w_full()
            .rounded(px(0.0))
            .bg(tokens.surface.inset)
            .child(
                MediaStage::new("LutPreviewStage")
                    .original(self.original_image.clone())
                    .preview(self.preview_image.clone())
                    .image_size(self.frame_size)
                    .compare_mode(self.compare_mode)
                    .fit_mode(self.fit_mode)
                    .split_ratio(self.split_ratio)
                    .holding_original(self.holding_original)
                    .labels("原画面", "分离 LUT")
                    .empty_placeholder(EmptyState::new(
                        Icon::Lut,
                        "拖入 .cube LUT 与参考图片/视频",
                        "支持 3D LUT 色彩与光影独立分离；视频实时预览走 libmpv + D3D11 GPU 主路",
                    ))
                    .on_split_change(cx.listener(|this, r: &f32, _, cx| {
                        this.split_ratio = *r;
                        cx.notify();
                    }))
                    .on_drop_paths(cx.listener(|this, paths: &Vec<PathBuf>, window, cx| {
                        this.handle_dropped_paths(paths, window, cx);
                    })),
            );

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
        let mode_card = |cx: &mut Context<Self>,
                         mode: &'static str,
                         idx: usize,
                         title: &'static str,
                         desc: &'static str| {
            let selected = self.params.mode == mode;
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
                .border_color(if selected {
                    tokens.accent.base
                } else {
                    tokens.border.normal
                })
                .bg(if selected {
                    tokens.accent.subtle
                } else {
                    tokens.surface.inset
                })
                .cursor(CursorStyle::PointingHand)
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
                    .child(mode_card(cx, "color", 0, "保留色彩", "保持原片明暗"))
                    .child(mode_card(cx, "light", 1, "保留明暗", "保持原片色彩")),
            )
            .child(
                div()
                    .flex()
                    .flex_row()
                    .gap(px(7.0))
                    .child(mode_card(
                        cx,
                        "rebuild",
                        2,
                        "色彩明暗混合",
                        "分别调节色彩与明暗比例",
                    ))
                    .child(mode_card(cx, "original", 3, "原始效果", "直接套用原 LUT")),
            );

        let controls_panel = div()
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
                                        .child(
                                            NumberField::new(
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
                                            })),
                                        ),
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
                                        .child(
                                            NumberField::new(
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
                                            })),
                                        ),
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
                                        .child(
                                            NumberField::new(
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
                                            })),
                                        ),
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

        let focus_handle = self.focus_handle.clone();
        div()
            .id("LutPage")
            .track_focus(&focus_handle)
            .size_full()
            .overflow_y_scrollbar()
            .on_mouse_down(MouseButton::Left, cx.listener(|this, _, window, cx| {
                if !this.lut_search_input.focus_handle(cx).is_focused(window) {
                    window.focus(&this.focus_handle, cx);
                }
            }))
            .on_key_down(cx.listener(|this, ev: &KeyDownEvent, window, cx| {
                this.handle_key_down(ev, window, cx);
            }))
            .on_key_up(cx.listener(|this, ev: &KeyUpEvent, window, cx| {
                this.handle_key_up(ev, window, cx);
            }))
            .child(
                PageScaffold::new("分离 LUT")
                    .subtitle("把 3D LUT 拆分为独立色彩与光影层，D3D11 GPU 实时对照并高精度回检导出 .cube")
                    .badge(Badge::new(
                        if self.mpv_available {
                            "libmpv + D3D11 GPU"
                        } else {
                            "静图 / D3D11 GPU"
                        },
                        BadgeTone::Accent,
                    ))
                    .insets(PageId::Lut.insets())
                    .actions([header_actions.into_any_element()])
                    .body(move |width| {
                        let main_split = if width == WidthClass::Wide {
                            div()
                                .flex()
                                .flex_row()
                                .items_start()
                                .gap(px(space::MD))
                                .child(left_stage_col)
                                .child(div().w(px(344.0)).flex_shrink_0().child(controls_panel))
                        } else {
                            div()
                                .flex()
                                .flex_col()
                                .gap(px(space::MD))
                                .child(left_stage_col)
                                .child(controls_panel)
                        };

                        div()
                            .flex()
                            .flex_col()
                            .gap(px(space::MD))
                            .when_some(notice_el, |d, n| d.child(n))
                            .when_some(switcher_card, |d, sw| d.child(sw))
                            .child(main_split)
                    }),
            )
    }
}
