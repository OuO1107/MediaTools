use crate::app_state::AppState;
use crate::pages::home::page::HomePage;
use crate::pages::home::tiles::{HomeTileKind, arrow_element, keycap_badge, render_illustration};
use crate::pages::{NavParam, PageId};
use gpui_kit::base::{Spring, spring};
use gpui_kit::{
    AnyElement, BoxShadow, Context, CursorStyle, ElementId, ExternalPaths, FontWeight,
    InteractiveElement, IntoElement, ParentElement as _, Render, Role, StatefulInteractiveElement,
    Styled as _, TestSupportExt as _, Window, div, prelude::FluentBuilder as _, px,
};
use mt_services::HomeLiveSummary;
use mt_ui::motion::{hover_spring, release_spring};
use mt_ui::tokens::mix_srgb;
use mt_ui::{ActiveTokens as _, Button, Scheme, Tokens, font_size, fonts, layout, radius};
use std::time::Duration;

struct TileTexts {
    title: String,
    description: String,
    status: String,
    badge: Option<(String, bool)>,
}

fn tile_texts(tile: HomeTileKind, summary: &HomeLiveSummary) -> TileTexts {
    match tile {
        HomeTileKind::Sorter => TileTexts {
            title: "整理素材".into(),
            description: "视频 / 图片 / RAW · 拖入目录即开工".into(),
            status: "16:9 / 9:16".into(),
            badge: None,
        },
        HomeTileKind::Ingest => {
            let drive = summary.drives.first();
            let title = drive
                .map(|d| {
                    if d.label.trim().is_empty() {
                        d.root.clone()
                    } else {
                        format!("{}（{}）", d.label, d.root)
                    }
                })
                .unwrap_or_else(|| "尚未插入存储卡".into());
            let description = drive
                .map(|d| {
                    format!(
                        "{:.1} GB · 只读拷入 · 按后缀自动归类",
                        d.total_bytes as f64 / 1_073_741_824.0
                    )
                })
                .unwrap_or_else(|| "只读拷入 · 按后缀自动归类".into());
            let status = drive
                .map(|d| format!("已用 {:.0}%", d.used_ratio() * 100.0))
                .unwrap_or_else(|| "等待插卡".into());
            TileTexts {
                title,
                description,
                status,
                badge: Some((format!("{} 张卡", summary.drives.len()), false)),
            }
        }
        HomeTileKind::PhotoLayout => TileTexts {
            title: "排成一张拼图".into(),
            description: "多张照片 · 横纵网格与等高行导出".into(),
            status: "JPG / PNG".into(),
            badge: None,
        },
        HomeTileKind::Lut => TileTexts {
            title: "颜色 / 光影独立拆解".into(),
            description: "拆解色彩与明暗 · 支持 S-Log3 还原".into(),
            status: "33³ / 65³".into(),
            badge: None,
        },
        HomeTileKind::Timeline => TileTexts {
            title: summary
                .latest_draft_title
                .clone()
                .unwrap_or_else(|| "尚未发现剪映草稿".into()),
            description: summary
                .latest_draft_detail
                .clone()
                .unwrap_or_else(|| "剪映草稿转达芬奇 XML".into()),
            status: if summary.draft_count == 0 {
                "XML".into()
            } else {
                format!("{} 份草稿", summary.draft_count)
            },
            badge: None,
        },
        HomeTileKind::Watermark => {
            let landscape = if summary.watermark_landscape_ready {
                "就绪"
            } else {
                "未设置"
            };
            let portrait = if summary.watermark_portrait_ready {
                "就绪"
            } else {
                "未设置"
            };
            TileTexts {
                title: summary
                    .watermark_preset_name
                    .clone()
                    .unwrap_or_else(|| "暂无预设".into()),
                description: format!("横版{landscape} · 竖版{portrait}"),
                status: "拖入加印".into(),
                badge: None,
            }
        }
        HomeTileKind::FormatConvert => TileTexts {
            title: "聚合音视频与图片转换".into(),
            description: "音频 · 视频 · 图片 · 加密音乐 · 原文件不动".into(),
            status: "原样还原".into(),
            badge: Some(("无损优先".into(), true)),
        },
        HomeTileKind::AssetParser => TileTexts {
            title: "解析并下载素材".into(),
            description: "多平台直链 · 预览与画质自选".into(),
            status: "链接下载".into(),
            badge: None,
        },
        HomeTileKind::BossKey => {
            let lifecycle = if summary.boss_lifecycle.trim().is_empty() {
                "就绪".to_string()
            } else {
                summary.boss_lifecycle.clone()
            };
            let target = if summary.boss_target_summary.trim().is_empty() {
                "→ 未绑定窗口".to_string()
            } else {
                summary.boss_target_summary.clone()
            };
            TileTexts {
                title: "一键隐藏指定窗口".into(),
                description: target,
                status: String::new(),
                badge: Some((lifecycle, false)),
            }
        }
    }
}

fn tag_chip(
    text: &str,
    fg: gpui_kit::Hsla,
    bg: gpui_kit::Hsla,
    border: gpui_kit::Hsla,
) -> AnyElement {
    div()
        .h(px(20.0))
        .px(px(7.0))
        .rounded(px(5.0))
        .bg(bg)
        .border_1()
        .border_color(border)
        .flex()
        .items_center()
        .text_size(px(font_size::MICRO))
        .font_family(fonts::MONO)
        .text_color(fg)
        .child(text.to_string())
        .into_any_element()
}

#[allow(clippy::too_many_arguments)]
fn render_tile(
    tile: HomeTileKind,
    summary: &HomeLiveSummary,
    tokens: &Tokens,
    width: f32,
    row_height: f32,
    pad_x: f32,
    pad_y: f32,
    hovered: bool,
    elapsed_ms: f32,
    reduce_motion: bool,
    window: &mut Window,
    cx: &mut Context<HomePage>,
) -> AnyElement {
    let texts = tile_texts(tile, summary);
    let tokens_copy = *tokens;
    let id_base = tile.element_id();
    let motion_spring = if hovered {
        hover_spring()
    } else {
        release_spring()
    };
    let motion_policy = if reduce_motion {
        motion_spring.with_travel(false)
    } else {
        motion_spring
    };
    // M2：首页卡 hover 上浮 -4px、箭头斜向 (3.5,-3.5) 滑出 + 透明度 .62→1。
    let lift = spring(
        (ElementId::Name(format!("{id_base}-lift").into()), "lift"),
        if hovered { -4.0f32 } else { 0.0f32 },
        motion_policy,
        window,
        cx,
    );
    let arrow_dx = spring(
        (ElementId::Name(format!("{id_base}-arrow-x").into()), "dx"),
        if hovered { 3.5f32 } else { 0.0f32 },
        motion_policy,
        window,
        cx,
    );
    let arrow_dy = spring(
        (ElementId::Name(format!("{id_base}-arrow-y").into()), "dy"),
        if hovered { -3.5f32 } else { 0.0f32 },
        motion_policy,
        window,
        cx,
    );
    let arrow_opacity = spring(
        (ElementId::Name(format!("{id_base}-arrow-o").into()), "o"),
        if hovered { 1.0f32 } else { 0.62f32 },
        motion_policy,
        window,
        cx,
    );
    // 底色/描边 180ms 过渡（原版 HomePage.xaml VisualTransition 180ms）。
    let color_policy = Spring::new(Duration::from_millis(180))
        .with_damping(1.0)
        .with_epsilon(0.005);
    let color_t = spring(
        (
            ElementId::Name(format!("{id_base}-bg").into()),
            "hover-color",
        ),
        if hovered { 1.0f32 } else { 0.0f32 },
        if reduce_motion {
            color_policy.with_travel(false)
        } else {
            color_policy
        },
        window,
        cx,
    );
    let bg = mix_srgb(tokens.surface.card, tokens.home.tile_hover, color_t);
    let border = mix_srgb(tokens.border.normal, tokens.accent.border, color_t);
    let shadow_alpha = if tokens.scheme == Scheme::Dark {
        0.42 * color_t
    } else {
        0.11 * color_t
    };
    let shadow_ink = if tokens.scheme == Scheme::Dark {
        tokens.surface.window
    } else {
        tokens.text.primary
    }
    .opacity(shadow_alpha);
    let shadow = vec![
        BoxShadow::new(px(0.0), px(4.0 + 6.0 * color_t), shadow_ink)
            .blur_radius(px(18.0 + 8.0 * color_t))
            .spread_radius(px(0.0)),
    ];

    let mut card = div()
        .id(tile.element_id())
        .test_support()
        .role(Role::Button)
        .accessibility_id(tile.element_id())
        .aria_label(format!(
            "{}，{}，{}",
            tile.module_label(),
            texts.title,
            texts.description
        ))
        .relative()
        .top(px(lift))
        .flex()
        .flex_col()
        .justify_between()
        .w(px(width))
        .h(px(row_height))
        .px(px(pad_x))
        .py(px(pad_y))
        .rounded(px(radius::CARD))
        .bg(bg)
        .border_1()
        .border_color(border)
        .shadow(shadow)
        .cursor(CursorStyle::PointingHand)
        .active(move |s| {
            s.bg(tokens_copy.accent.subtle)
                .border_color(tokens_copy.accent.base)
        })
        .on_hover(cx.listener(move |this, hovered: &bool, _window, cx| {
            this.set_tile_hover(tile, *hovered, cx);
        }))
        .on_click(cx.listener(move |this, _, window, cx| {
            this.open_tile(tile, window, cx);
        }));

    if tile.accepts_drop() {
        card = card
            .drag_over::<ExternalPaths>(move |style, _, _, _| {
                style
                    .border_2()
                    .border_color(tokens_copy.accent.base)
                    .bg(tokens_copy.accent.subtle)
            })
            .on_drop(cx.listener(move |this, paths: &ExternalPaths, window, cx| {
                let list = paths.paths().to_vec();
                this.drop_paths(tile, list, window, cx);
            }));
    }

    let mut top_row = div().flex().flex_row().items_center().gap(px(6.0)).child(
        div()
            .text_size(px(font_size::META))
            .font_family(fonts::MONO)
            .font_weight(FontWeight::MEDIUM)
            .text_color(tokens.text.tertiary)
            .child(tile.module_label()),
    );
    if let Some((badge_text, success)) = texts.badge {
        let (fg, bg, border) = if success {
            (
                tokens.status.success,
                tokens.status.success_subtle,
                tokens.status.success_border,
            )
        } else {
            (
                tokens.accent.text,
                tokens.accent.subtle,
                tokens.accent.border,
            )
        };
        top_row = top_row.child(tag_chip(&badge_text, fg, bg, border));
    }

    let stage = div()
        .relative()
        .w_full()
        .h(px(92.0))
        .flex()
        .items_center()
        .justify_center()
        .overflow_hidden()
        .rounded(px(radius::CONTROL))
        .bg(tokens.surface.inset)
        .border_1()
        .border_color(tokens.border.subtle)
        .child(render_illustration(tile, tokens, elapsed_ms, reduce_motion));

    let mut status_area = div().flex().flex_row().items_end().gap(px(4.0));
    if tile == HomeTileKind::BossKey && !summary.boss_hotkey_caps.is_empty() {
        for (cap, modifier) in &summary.boss_hotkey_caps {
            status_area = status_area.child(keycap_badge(tokens, cap, *modifier, 22.0));
        }
    } else if tile != HomeTileKind::BossKey {
        let fg = if tile == HomeTileKind::FormatConvert {
            tokens.status.success
        } else {
            tokens.text.tertiary
        };
        status_area = status_area.child(tag_chip(
            &texts.status,
            fg,
            tokens.surface.inset,
            tokens.border.normal,
        ));
    }

    let bottom_row = div()
        .flex()
        .flex_row()
        .items_end()
        .justify_between()
        .gap(px(10.0))
        .child(
            div()
                .flex()
                .flex_col()
                .gap(px(2.0))
                .min_w_0()
                .flex_1()
                .child(
                    div()
                        .text_size(px(font_size::HOME_TITLE))
                        .font_weight(FontWeight::SEMIBOLD)
                        .text_color(tokens.text.primary)
                        .overflow_hidden()
                        .text_ellipsis()
                        .child(texts.title),
                )
                .child(
                    div()
                        .text_size(px(font_size::META))
                        .text_color(tokens.text.tertiary)
                        .overflow_hidden()
                        .text_ellipsis()
                        .child(texts.description),
                ),
        )
        .child(status_area);

    card.child(arrow_element(
        tokens,
        arrow_dx,
        arrow_dy,
        arrow_opacity,
        hovered,
    ))
    .child(top_row)
    .child(stage)
    .child(bottom_row)
    .into_any_element()
}

fn render_workflow_button(
    id: &'static str,
    label: &'static str,
    target: PageId,
    cx: &mut Context<HomePage>,
) -> AnyElement {
    Button::new(id, label)
        .compact()
        .on_click(cx.listener(move |_this, _, window, cx| {
            AppState::navigate(target, None, window, cx);
        }))
        .into_any_element()
}

impl Render for HomePage {
    fn render(&mut self, window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let tokens = *cx.tokens();
        let win_w = f32::from(window.viewport_size().width);
        let pad = layout::HOME_INSETS.resolve(win_w);
        let content_w = (win_w - pad.left - pad.right).max(240.0);
        let narrow = win_w < 680.0;
        let cols: usize = if win_w >= 1000.0 {
            3
        } else if win_w >= 680.0 {
            2
        } else {
            1
        };
        let gap = if win_w >= 1440.0 { 14.0 } else { 12.0 };
        let row_height = if narrow { 182.0 } else { 186.0 };
        let card_w = ((content_w - gap * (cols as f32 - 1.0)) / cols as f32).max(180.0);
        let spacious = win_w >= 1440.0;
        let tile_pad_x = if spacious { 18.0 } else { 16.0 };
        let tile_pad_y = if spacious { 15.0 } else { 13.0 };
        let greeting_size = if narrow {
            22.0
        } else if spacious {
            30.0
        } else {
            26.0
        };
        let greeting_line_h = if narrow {
            26.0
        } else if spacious {
            34.0
        } else {
            30.0
        };
        let reduce_motion = HomePage::is_reduce_motion(cx);
        let hovered_tile = self.hovered_tile;
        let hover_elapsed_ms = if reduce_motion {
            0.0
        } else {
            self.hover_started
                .map(|started| started.elapsed().as_secs_f32() * 1000.0)
                .unwrap_or(0.0)
        };

        let greeting_block = div()
            .flex()
            .flex_col()
            .gap(px(2.0))
            .child(
                div()
                    .id("HomeDate")
                    .test_support()
                    .aria_label(self.date_line.clone())
                    .text_size(px(font_size::META))
                    .font_family(fonts::MONO)
                    .font_weight(FontWeight::MEDIUM)
                    .text_color(tokens.text.tertiary)
                    .child(self.date_line.clone()),
            )
            .child(
                div()
                    .id("HomeGreeting")
                    .test_support()
                    .aria_label(self.greeting_line())
                    .text_size(px(greeting_size))
                    .line_height(px(greeting_line_h))
                    .font_weight(FontWeight::SEMIBOLD)
                    .font_family(fonts::DISPLAY)
                    .text_color(tokens.text.primary)
                    .child(self.greeting_line()),
            );

        let clock_block = div()
            .flex()
            .flex_col()
            .gap(px(2.0))
            .when(!narrow, |d| d.items_end())
            .child(
                div()
                    .id("HomeClock")
                    .test_support()
                    .aria_label(self.clock_text.clone())
                    .text_size(px(font_size::COUNTER))
                    .font_family(fonts::MONO)
                    .text_color(tokens.text.primary)
                    .child(self.clock_text.clone()),
            )
            .child(
                div()
                    .id("HomeClockLabel")
                    .test_support()
                    .text_size(px(font_size::META))
                    .font_family(fonts::MONO)
                    .text_color(tokens.text.tertiary)
                    .child("25 FPS · 实时时间码"),
            );

        let greeting_row = div()
            .w_full()
            .flex()
            .when(narrow, |d| d.flex_col().items_start().gap(px(4.0)))
            .when(!narrow, |d| {
                d.flex_row().items_end().justify_between().gap(px(16.0))
            })
            .child(greeting_block)
            .child(clock_block);

        let workflow = div()
            .w_full()
            .flex()
            .flex_row()
            .flex_wrap()
            .items_center()
            .gap(px(6.0))
            .child(render_workflow_button(
                "HomeFlowIngest",
                "插卡收卡",
                PageId::Ingest,
                cx,
            ))
            .child(workflow_arrow(&tokens))
            .child(render_workflow_button(
                "HomeFlowSorter",
                "横竖分类",
                PageId::Sorter,
                cx,
            ))
            .child(workflow_arrow(&tokens))
            .child(render_workflow_button(
                "HomeFlowTimeline",
                "剪映转达芬奇",
                PageId::Timeline,
                cx,
            ))
            .child(workflow_arrow(&tokens))
            .child(render_workflow_button(
                "HomeFlowLut",
                "分离 LUT 调色",
                PageId::Lut,
                cx,
            ))
            .child(workflow_arrow(&tokens))
            .child(render_workflow_button(
                "HomeFlowWatermark",
                "批量水印",
                PageId::Watermark,
                cx,
            ));

        let update_banner = self.update_banner.as_ref().map(|text| {
            div()
                .id("HomeUpdateBanner")
                .test_support()
                .role(Role::Button)
                .accessibility_id("HomeUpdateBanner")
                .aria_label(text.clone())
                .w_full()
                .flex()
                .flex_row()
                .items_center()
                .gap(px(8.0))
                .px(px(12.0))
                .py(px(8.0))
                .rounded(px(radius::CONTROL))
                .bg(tokens.accent.subtle)
                .border_1()
                .border_color(tokens.accent.border)
                .cursor(CursorStyle::PointingHand)
                .hover(move |s| s.border_color(tokens.accent.base))
                .on_click(cx.listener(|_this, _, window, cx| {
                    AppState::navigate(
                        PageId::Settings,
                        Some(NavParam::Section("updates".into())),
                        window,
                        cx,
                    );
                }))
                .child(
                    div()
                        .w(px(8.0))
                        .h(px(8.0))
                        .rounded(px(4.0))
                        .bg(tokens.accent.base),
                )
                .child(
                    div()
                        .flex_1()
                        .min_w_0()
                        .text_size(px(font_size::COMPACT))
                        .font_weight(FontWeight::MEDIUM)
                        .text_color(tokens.text.primary)
                        .child(text.clone()),
                )
                .child(
                    div()
                        .text_size(px(font_size::CAPTION))
                        .font_weight(FontWeight::SEMIBOLD)
                        .text_color(tokens.accent.text)
                        .child("查看更新 →"),
                )
        });

        let missing_banner = (!self.summary.missing_tools.is_empty()).then(|| {
            let names = self.summary.missing_tools.join("、");
            let summary_text = format!("未检测到 {names} · 点击查看受影响功能并前往设置下载");
            div()
                .id("HomeMissingToolsBanner")
                .test_support()
                .role(Role::Button)
                .accessibility_id("HomeMissingToolsBanner")
                .aria_label(summary_text.clone())
                .flex()
                .flex_row()
                .items_center()
                .gap(px(6.0))
                .px(px(10.0))
                .py(px(6.0))
                .rounded(px(radius::COMPACT))
                .border_1()
                .border_color(tokens.status.error_border)
                .bg(tokens.status.error_subtle)
                .cursor(CursorStyle::PointingHand)
                .on_click(cx.listener(|_this, _, window, cx| {
                    AppState::navigate(
                        PageId::Settings,
                        Some(NavParam::Section("tools".into())),
                        window,
                        cx,
                    );
                }))
                .child(
                    div()
                        .text_size(px(font_size::COMPACT))
                        .font_weight(FontWeight::MEDIUM)
                        .text_color(tokens.status.error)
                        .child(summary_text),
                )
        });

        let mut grid = div().w_full().flex().flex_row().flex_wrap().gap(px(gap));
        for tile in HomeTileKind::ALL {
            let is_hovered = hovered_tile == Some(tile);
            let elapsed = if is_hovered { hover_elapsed_ms } else { 0.0 };
            grid = grid.child(render_tile(
                tile,
                &self.summary,
                &tokens,
                card_w,
                row_height,
                tile_pad_x,
                tile_pad_y,
                is_hovered,
                elapsed,
                reduce_motion,
                window,
                cx,
            ));
        }

        div()
            .id("HomePage")
            .track_focus(&self.focus_handle)
            .size_full()
            .overflow_y_scroll()
            .bg(tokens.surface.window)
            .text_color(tokens.text.primary)
            .child(
                div()
                    .flex()
                    .flex_col()
                    .w_full()
                    .pt(px(pad.top))
                    .pb(px(pad.bottom))
                    .pl(px(pad.left))
                    .pr(px(pad.right))
                    .gap(px(8.0))
                    .child(greeting_row)
                    .child(workflow)
                    .when_some(update_banner, |d, banner| d.child(banner))
                    .when_some(missing_banner, |d, banner| d.child(banner))
                    .child(div().h(px(2.0)))
                    .child(grid),
            )
    }
}

fn workflow_arrow(tokens: &Tokens) -> AnyElement {
    div()
        .text_size(px(11.0))
        .text_color(tokens.text.tertiary)
        .child("→")
        .into_any_element()
}
