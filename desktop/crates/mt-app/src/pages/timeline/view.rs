use crate::pages::timeline::board::{render_timeline_board, visible_lanes};
use crate::pages::timeline::page::{
    DetailFilter, DetailItem, DetailKind, DraftCache, DraftFilter, TimelinePage,
    format_duration_meta,
};
use gpui_kit::base::animation::cubic_bezier;
use gpui_kit::{
    Animation, AnimationExt, AnyElement, Context, CursorStyle, ElementId, FontWeight,
    InteractiveElement, IntoElement, ParentElement as _, Render, Role, SharedString,
    StatefulInteractiveElement, Styled as _, TestSupportExt as _, Window, div,
    prelude::FluentBuilder as _, px, uniform_list,
};
use mt_contract::timeline::DiscoveredDraft;
use mt_ui::{
    ActiveTokens as _, Badge, BadgeTone, Button, Card, Disclosure, EmptyState, Icon, InlineNotice,
    NoticeSeverity, PageScaffold, ProgressLine, QueueList, Select, Switch, TextField, Tokens,
    WidthClass, font_size, layout, radius, space,
};
use std::path::Path;
use std::time::Duration;

#[derive(Clone)]
struct DraftRow {
    draft: DiscoveredDraft,
    cache: Option<DraftCache>,
    selected: bool,
}

fn format_modified_ticks(ticks: i64) -> String {
    if ticks <= 0 {
        return "未知修改时间".into();
    }
    let unix_secs = if ticks > 116_444_736_000_000_000 {
        (ticks - 116_444_736_000_000_000) / 10_000_000
    } else if ticks > 10_000_000_000 {
        ticks / 1000
    } else {
        ticks
    };
    let days = unix_secs.div_euclid(86_400);
    let secs_of_day = unix_secs.rem_euclid(86_400);
    // Howard Hinnant 的 civil_from_days 算法：1970-01-01 起的天数转公历年月日。
    let z = days + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let mut y = yoe + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = if mp < 10 { mp + 3 } else { mp - 9 };
    if m <= 2 {
        y += 1;
    }
    let hh = secs_of_day / 3600;
    let mm = (secs_of_day % 3600) / 60;
    format!("{y:04}-{m:02}-{d:02} {hh:02}:{mm:02}")
}

fn render_draft_row(
    row: &DraftRow,
    index: usize,
    tokens: &Tokens,
    cx: &mut Context<TimelinePage>,
) -> AnyElement {
    let draft = &row.draft;
    let row_id = format!("TimelineDraftItem-{index}");
    let path = draft.json_path.clone();
    let selected = row.selected;
    let indent = if draft.is_sub_timeline { 10.0 } else { 0.0 };
    let project_name = Path::new(&draft.project_path)
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or("未分组")
        .to_string();

    let mut info = div()
        .flex()
        .flex_col()
        .flex_1()
        .min_w_0()
        .gap(px(2.0))
        .child(
            div()
                .flex()
                .flex_row()
                .items_center()
                .gap(px(6.0))
                .min_w_0()
                .child(
                    div()
                        .text_size(px(font_size::COMPACT))
                        .font_weight(FontWeight::SEMIBOLD)
                        .text_color(tokens.text.primary)
                        .overflow_hidden()
                        .child(draft.title.clone()),
                )
                .when(draft.is_sub_timeline, |d| {
                    d.child(Badge::new("子时间线", BadgeTone::Info))
                })
                .when(
                    row.cache
                        .as_ref()
                        .is_some_and(|cache| cache.parsed && !cache.ready),
                    |d| d.child(Badge::new("FAILED", BadgeTone::Error)),
                )
                .child(
                    div()
                        .flex()
                        .items_center()
                        .justify_center()
                        .child(Icon::Lock.element(11.0).text_color(tokens.text.tertiary)),
                ),
        );

    if !draft.subtitle.trim().is_empty() {
        info = info.child(
            div()
                .text_size(px(font_size::BADGE))
                .text_color(tokens.text.secondary)
                .overflow_hidden()
                .child(draft.subtitle.clone()),
        );
    } else if !project_name.is_empty() {
        info = info.child(
            div()
                .text_size(px(font_size::BADGE))
                .text_color(tokens.text.secondary)
                .overflow_hidden()
                .child(format!("项目：{project_name}")),
        );
    }

    info = info.child(
        div()
            .flex()
            .flex_row()
            .items_center()
            .gap(px(6.0))
            .text_size(px(font_size::BADGE_SMALL))
            .text_color(tokens.text.tertiary)
            .child(format_modified_ticks(draft.modified_ticks)),
    );

    if let Some(cache) = &row.cache {
        let mut badges: Vec<AnyElement> = Vec::new();
        let items = [
            ("变速", cache.speed_count),
            ("转场", cache.transition_count),
            ("特效", cache.effect_count),
            ("关键帧", cache.keyframe_count),
            ("标记", cache.flag_count),
        ];
        for (label, count) in items {
            if count > 0 {
                badges.push(
                    div()
                        .px(px(5.0))
                        .py(px(1.0))
                        .rounded(px(radius::TAG))
                        .bg(tokens.surface.inset)
                        .border_1()
                        .border_color(tokens.border.subtle)
                        .text_size(px(font_size::BADGE_SMALL))
                        .text_color(tokens.text.secondary)
                        .child(format!("{label} {count}"))
                        .into_any_element(),
                );
            }
        }
        if !badges.is_empty() {
            info = info.child(
                div()
                    .flex()
                    .flex_row()
                    .flex_wrap()
                    .items_center()
                    .gap(px(4.0))
                    .children(badges),
            );
        }
    }

    div()
        .id(ElementId::Name(SharedString::from(row_id.clone())))
        .test_support()
        .role(Role::Button)
        .accessibility_id(row_id)
        .aria_label(draft.title.clone())
        .w_full()
        .h(px(72.0))
        .flex()
        .flex_row()
        .items_center()
        .gap(px(space::SM))
        .pl(px(8.0 + indent))
        .pr(px(8.0))
        .rounded(px(radius::CONTROL))
        .bg(if selected {
            tokens.accent.subtle
        } else {
            tokens.surface.card.opacity(0.0)
        })
        .border_1()
        .border_color(if selected {
            tokens.accent.border
        } else {
            tokens.border.subtle.opacity(0.0)
        })
        .cursor(CursorStyle::PointingHand)
        .hover(move |s| s.bg(tokens.surface.hover))
        .on_click(cx.listener(move |this, _, window, cx| {
            this.select_path(&path, window, cx);
        }))
        .when(draft.is_sub_timeline, |d| {
            d.child(
                div()
                    .w(px(2.0))
                    .h(px(34.0))
                    .rounded(px(radius::FULL))
                    .bg(tokens.accent.border),
            )
        })
        .child(
            div()
                .w(px(48.0))
                .h(px(32.0))
                .flex_none()
                .rounded(px(radius::TAG))
                .bg(tokens.surface.recessed)
                .border_1()
                .border_color(tokens.border.subtle)
                .flex()
                .items_center()
                .justify_center()
                .child(
                    Icon::Timeline
                        .element(16.0)
                        .text_color(tokens.text.tertiary),
                ),
        )
        .child(info)
        .into_any_element()
}

/// 详细标记单行（虚拟列表复用，行高固定 22px）。
fn render_detail_row(
    item: &DetailItem,
    ix: usize,
    tokens: &Tokens,
    cx: &mut Context<TimelinePage>,
) -> AnyElement {
    let id = format!("TimelineDetailItem-{ix}");
    let jump = item.jump;
    let kind_label = match item.kind {
        DetailKind::Speed => "变速",
        DetailKind::Transition => "转场",
        DetailKind::Effect => "特效",
        DetailKind::Keyframe => "关键帧",
    };
    div()
        .id(ElementId::Name(SharedString::from(id.clone())))
        .test_support()
        .role(Role::Button)
        .accessibility_id(id)
        .aria_label(format!("{} {}", item.time_text, item.title))
        .w_full()
        .h(px(22.0))
        .flex()
        .flex_row()
        .items_center()
        .gap(px(space::SM))
        .px(px(8.0))
        .rounded(px(radius::TAG))
        .cursor(CursorStyle::PointingHand)
        .hover(move |s| s.bg(tokens.surface.hover))
        .on_click(cx.listener(move |this, _, _, cx| {
            this.jump_to_seconds(jump, cx);
        }))
        .child(
            div()
                .w(px(64.0))
                .text_size(px(font_size::BADGE))
                .text_color(tokens.accent.text)
                .child(item.time_text.clone()),
        )
        .child(
            div()
                .px(px(5.0))
                .py(px(1.0))
                .rounded(px(radius::TAG))
                .bg(tokens.surface.recessed)
                .text_size(px(font_size::BADGE_SMALL))
                .text_color(tokens.text.secondary)
                .child(kind_label),
        )
        .child(
            div()
                .text_size(px(font_size::CAPTION))
                .font_weight(FontWeight::MEDIUM)
                .text_color(tokens.text.primary)
                .child(item.title.clone()),
        )
        .child(
            div()
                .flex_1()
                .min_w_0()
                .text_size(px(font_size::BADGE))
                .text_color(tokens.text.tertiary)
                .overflow_hidden()
                .child(item.detail.clone()),
        )
        .into_any_element()
}

impl TimelinePage {
    fn render_draft_list(
        &self,
        rows: &[DraftRow],
        tokens: &Tokens,
        cx: &mut Context<Self>,
    ) -> AnyElement {
        let entity = cx.entity().clone();
        let rows_snapshot = rows.to_vec();
        let tokens_copy = *tokens;
        let has_any = !self.drafts.is_empty();
        QueueList::new(
            "TimelineDraftList",
            rows.len(),
            72.0,
            move |visible_idx, _, cx| {
                let Some(row) = rows_snapshot.get(visible_idx).cloned() else {
                    return div().into_any_element();
                };
                entity.update(cx, |_page, cx| {
                    render_draft_row(&row, visible_idx, &tokens_copy, cx)
                })
            },
        )
        .height(380.0)
        .scroll_handle(self.draft_scroll.clone())
        .empty(EmptyState::new(
            Icon::Timeline,
            if has_any {
                "当前筛选下没有匹配的草稿"
            } else {
                "尚未发现剪映草稿"
            },
            if has_any {
                "可调整搜索关键词或筛选条件查看其它草稿。"
            } else {
                "点击「扫描草稿」或「选择根目录」指定剪映草稿位置。"
            },
        ))
        .into_any_element()
    }
}

impl Render for TimelinePage {
    fn render(&mut self, window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let tokens = *cx.tokens();
        let (all_c, ready_c, flags_c) = self.counts();
        let filtered = self.filtered_drafts();
        let rows: Vec<DraftRow> = filtered
            .iter()
            .map(|d| DraftRow {
                cache: self.cache.get(&d.json_path).cloned(),
                selected: self
                    .selected_path
                    .as_deref()
                    .is_some_and(|p| p.eq_ignore_ascii_case(&d.json_path)),
                draft: d.clone(),
            })
            .collect();

        let filter = self.filter;
        let filter_button =
            |id: &'static str, label: String, target: DraftFilter, cx: &mut Context<Self>| {
                let btn = Button::new(id, label).on_click(cx.listener(move |this, _, _, cx| {
                    this.set_filter(target, cx);
                }));
                if filter == target {
                    btn.primary()
                } else {
                    btn.secondary().compact()
                }
            };

        let draft_list = self.render_draft_list(&rows, &tokens, cx);

        let draft_panel = Card::new().padding(8.0).child(
            div()
                .flex()
                .flex_col()
                .gap(px(space::SM))
                .w_full()
                .child(
                    div()
                        .id("TimelineDraftRefreshText")
                        .test_support()
                        .accessibility_id("TimelineDraftRefreshText")
                        .text_size(px(font_size::CAPTION))
                        .text_color(tokens.text.tertiary)
                        .child(self.scan_text.clone()),
                )
                .child(
                    TextField::new("TimelineDraftSearch", &self.search_input).prefix(Icon::Search),
                )
                .child(
                    div()
                        .flex()
                        .flex_row()
                        .items_center()
                        .gap(px(6.0))
                        .child(filter_button(
                            "TimelineFilterAll",
                            format!("全部 {all_c}"),
                            DraftFilter::All,
                            cx,
                        ))
                        .child(filter_button(
                            "TimelineFilterReady",
                            format!("就绪 {ready_c}"),
                            DraftFilter::Ready,
                            cx,
                        ))
                        .child(filter_button(
                            "TimelineFilterFlags",
                            format!("有标记 {flags_c}"),
                            DraftFilter::Flags,
                            cx,
                        )),
                )
                .child(
                    div()
                        .flex()
                        .flex_row()
                        .items_center()
                        .gap(px(space::SM))
                        .child(
                            div()
                                .text_size(px(font_size::LABEL))
                                .text_color(tokens.text.secondary)
                                .child("排序"),
                        )
                        .child(
                            div()
                                .flex_1()
                                .min_w_0()
                                .child(Select::new("TimelineDraftSortBox", &self.sort_select)),
                        ),
                )
                .child(draft_list),
        );

        let tag = self.draft_tag();
        let tag_tone = match tag {
            "RESOLVE READY" => BadgeTone::Success,
            "CONVERTING" | "PARSING" => BadgeTone::Info,
            "FAILED" => BadgeTone::Error,
            "CANCELLED" => BadgeTone::Warning,
            _ => BadgeTone::Neutral,
        };
        let title_text = self
            .selected_draft
            .as_ref()
            .map(|d| d.title.clone())
            .unwrap_or_else(|| "未选择草稿".to_string());

        let (dur_text, fps_text, res_text, clips_text, flags_text) = match &self.timeline {
            Some(tl) => {
                let dur = format_duration_meta(tl.duration_microseconds);
                let fps = if tl.fps > 0.0 {
                    format!("{:.2} fps", tl.fps)
                } else {
                    "—".into()
                };
                let res = if tl.resolution.trim().is_empty() {
                    "—".into()
                } else {
                    tl.resolution.clone()
                };
                let clip_count = if tl.clips.is_empty() {
                    tl.cached_clip_count.max(0) as usize
                } else {
                    tl.clips.len()
                };
                let flag_total = tl.flags.len()
                    + tl.speeds.len()
                    + tl.transitions.len()
                    + tl.effects.len()
                    + tl.keyframes.len();
                (
                    dur,
                    fps,
                    res,
                    format!("{clip_count} 个片段"),
                    format!("{flag_total} 个标记"),
                )
            }
            None => (
                "--:--:--.---".into(),
                "—".into(),
                "—".into(),
                "0 个片段".into(),
                "0 个标记".into(),
            ),
        };

        let meta_item = |id: &'static str, label: &'static str, value: String| {
            div()
                .id(id)
                .test_support()
                .accessibility_id(id)
                .flex()
                .flex_row()
                .items_center()
                .gap(px(4.0))
                .child(
                    div()
                        .text_size(px(font_size::BADGE))
                        .text_color(tokens.text.tertiary)
                        .child(label),
                )
                .child(
                    div()
                        .text_size(px(font_size::CAPTION))
                        .font_weight(FontWeight::MEDIUM)
                        .text_color(tokens.text.primary)
                        .child(value),
                )
        };

        // 起始时间码与 DF/NDF
        let df_allowed = self.df_allowed();
        let mode = self.timecode_mode;
        let fps_value = self.timeline.as_ref().map(|t| t.fps).unwrap_or(0.0);
        let df_btn = Button::new("TimelineDfSegment", "DF 丢帧")
            .on_click(cx.listener(|this, _, _, cx| this.set_timecode_mode(0, cx)))
            .disabled(!df_allowed);
        let df_btn = if mode == 0 {
            df_btn.primary()
        } else {
            df_btn.secondary()
        };
        let ndf_btn = Button::new("TimelineNdfSegment", "NDF 非丢帧")
            .on_click(cx.listener(|this, _, _, cx| this.set_timecode_mode(1, cx)));
        let ndf_btn = if mode == 1 {
            ndf_btn.primary()
        } else {
            ndf_btn.secondary()
        };

        let header_card = Card::new().padding(12.0).child(
            div()
                .flex()
                .flex_col()
                .gap(px(space::SM))
                .w_full()
                .child(
                    div()
                        .flex()
                        .flex_row()
                        .items_center()
                        .gap(px(space::SM))
                        .child(
                            div()
                                .id("TimelineDraftTitle")
                                .test_support()
                                .accessibility_id("TimelineDraftTitle")
                                .text_size(px(font_size::CARD_TITLE))
                                .font_weight(FontWeight::SEMIBOLD)
                                .text_color(tokens.text.primary)
                                .child(title_text),
                        )
                        .child(
                            div()
                                .id("TimelineDraftTag")
                                .test_support()
                                .accessibility_id("TimelineDraftTag")
                                .child(Badge::new(tag, tag_tone)),
                        ),
                )
                .child(
                    div()
                        .flex()
                        .flex_row()
                        .flex_wrap()
                        .items_center()
                        .gap(px(space::SM))
                        .child(
                            div()
                                .text_size(px(font_size::LABEL))
                                .font_weight(FontWeight::SEMIBOLD)
                                .text_color(tokens.text.secondary)
                                .child("起始时间码"),
                        )
                        .child(
                            div()
                                .w(px(150.0))
                                .child(TextField::new("TimelineTimecodeBox", &self.timecode_input)),
                        )
                        .child(df_btn)
                        .child(ndf_btn)
                        .child(
                            div()
                                .text_size(px(font_size::CAPTION))
                                .text_color(tokens.text.tertiary)
                                .child(format!("当前播放头 {}", self.current_timecode())),
                        ),
                )
                .when(self.timeline.is_some() && !df_allowed, |d| {
                    d.child(
                        div()
                            .id("TimelineDfHint")
                            .test_support()
                            .accessibility_id("TimelineDfHint")
                            .text_size(px(font_size::CAPTION))
                            .text_color(tokens.status.warning)
                            .child(format!(
                                "当前草稿帧率 {fps_value:.2} fps 不是 29.97 / 59.94，DF 丢帧不可用，已使用 NDF。"
                            )),
                    )
                })
                .child(
                    div()
                        .flex()
                        .flex_row()
                        .flex_wrap()
                        .items_center()
                        .gap(px(space::MD))
                        .child(meta_item("TimelineDurationText", "时长", dur_text))
                        .child(meta_item("TimelineFpsText", "帧率", fps_text))
                        .child(meta_item("TimelineResolutionText", "分辨率", res_text))
                        .child(meta_item("TimelineClipsText", "片段", clips_text))
                        .child(meta_item("TimelineFlagsText", "标记", flags_text)),
                ),
        );

        // 看板
        let (lanes, hidden_lanes) = visible_lanes(self);
        let expand_label = if self.expanded_tracks {
            format!("收起轨道（共 {} 条）", lanes.len())
        } else {
            format!("展开全部轨道（共 {} 条）", lanes.len() + hidden_lanes)
        };
        let board_el = render_timeline_board(self, cx);
        let playhead_timecode = self.current_timecode();
        let board_card = Card::new().padding(12.0).child(
            div()
                .flex()
                .flex_col()
                .gap(px(space::SM))
                .w_full()
                .child(
                    div()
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
                                .items_center()
                                .gap(px(space::SM))
                                .child(
                                    div()
                                        .text_size(px(font_size::CARD_TITLE))
                                        .font_weight(FontWeight::SEMIBOLD)
                                        .text_color(tokens.text.primary)
                                        .child("时间线看板"),
                                )
                                .child(
                                    div()
                                        .id("TimelinePlayheadTimecode")
                                        .test_support()
                                        .accessibility_id("TimelinePlayheadTimecode")
                                        .text_size(px(font_size::CAPTION))
                                        .text_color(tokens.accent.text)
                                        .child(format!("时间码 {playhead_timecode}")),
                                ),
                        )
                        .child(
                            div()
                                .flex()
                                .flex_row()
                                .items_center()
                                .gap(px(6.0))
                                .child(
                                    Button::new("TimelineZoomOut", "－")
                                        .compact()
                                        .disabled(self.zoom <= 1.0)
                                        .on_click(cx.listener(|this, _, _, cx| {
                                            this.set_zoom(this.zoom - 0.5, cx);
                                        })),
                                )
                                .child(
                                    div()
                                        .text_size(px(font_size::CAPTION))
                                        .text_color(tokens.text.tertiary)
                                        .child(format!("{:.0}%", self.zoom * 100.0)),
                                )
                                .child(
                                    Button::new("TimelineZoomIn", "＋")
                                        .compact()
                                        .disabled(self.zoom >= 4.0)
                                        .on_click(cx.listener(|this, _, _, cx| {
                                            this.set_zoom(this.zoom + 0.5, cx);
                                        })),
                                )
                                .child(
                                    Button::new("TimelineExpandTracksButton", expand_label)
                                        .compact()
                                        .icon(Icon::Layers)
                                        .on_click(cx.listener(|this, _, _, cx| {
                                            this.toggle_expanded_tracks(cx);
                                        })),
                                ),
                        ),
                )
                .child(board_el)
                .child(
                    div()
                        .flex()
                        .flex_row()
                        .flex_wrap()
                        .items_center()
                        .justify_between()
                        .gap(px(space::SM))
                        .child(
                            Button::new(
                                "TimelineDetailToggleButton",
                                if self.detail_open {
                                    "收起详细标记"
                                } else {
                                    "展开详细标记"
                                },
                            )
                            .compact()
                            .icon(if self.detail_open {
                                Icon::ChevronDown
                            } else {
                                Icon::ChevronRight
                            })
                            .on_click(cx.listener(|this, _, _, cx| {
                                this.toggle_detail_open(cx);
                            })),
                        )
                        .child(
                            div()
                                .id("TimelineDetailSummaryText")
                                .test_support()
                                .accessibility_id("TimelineDetailSummaryText")
                                .text_size(px(font_size::CAPTION))
                                .text_color(tokens.text.secondary)
                                .child(self.detail_summary()),
                        )
                        .when(hidden_lanes > 0, |d| {
                            d.child(
                                div()
                                    .id("TimelineHiddenLanesHint")
                                    .test_support()
                                    .accessibility_id("TimelineHiddenLanesHint")
                                    .text_size(px(font_size::CAPTION))
                                    .text_color(tokens.text.tertiary)
                                    .child(format!(
                                        "另有 {hidden_lanes} 条轨道未显示（可点右上角展开全部）。"
                                    )),
                            )
                        }),
                )
                .when(self.detail_open, |d| {
                    let (s_c, t_c, e_c, k_c) = self.detail_counts();
                    let filter_mode = self.detail_filter;
                    let detail_filter_btn =
                        |id: &'static str,
                         label: String,
                         target: DetailFilter,
                         cx: &mut Context<Self>| {
                            let btn = Button::new(id, label).on_click(cx.listener(
                                move |this, _, _, cx| {
                                    this.set_detail_filter(target, cx);
                                },
                            ));
                            if filter_mode == target {
                                btn.primary().compact()
                            } else {
                                btn.secondary().compact()
                            }
                        };
                    let filtered_items = self.filtered_detail_items();
                    let detail_count = filtered_items.len();
                    let list: AnyElement = if detail_count == 0 {
                        div()
                            .id("TimelineDetailList")
                            .test_support()
                            .accessibility_id("TimelineDetailList")
                            .w_full()
                            .max_h(px(68.0))
                            .overflow_y_scroll()
                            .flex()
                            .flex_col()
                            .gap(px(2.0))
                            .child(
                                div()
                                    .py(px(10.0))
                                    .text_size(px(font_size::CAPTION))
                                    .text_color(tokens.text.tertiary)
                                    .child("当前筛选下暂无详细标记。"),
                            )
                            .into_any_element()
                    } else {
                        // 详细标记可能有数万条（如 12 万片段合成草稿），只渲染可见行，避免 UI 线程卡死。
                        let entity = cx.entity().clone();
                        let items = filtered_items;
                        let tokens_copy = tokens;
                        div()
                            .id("TimelineDetailList")
                            .test_support()
                            .accessibility_id("TimelineDetailList")
                            .w_full()
                            .h(px(68.0))
                            .overflow_hidden()
                            .child(
                                uniform_list(
                                    ElementId::Name(SharedString::from("TimelineDetailList-rows")),
                                    detail_count,
                                    move |range: std::ops::Range<usize>, _, cx| {
                                        range
                                            .map(|ix| {
                                                let Some(item) = items.get(ix).cloned() else {
                                                    return div().into_any_element();
                                                };
                                                entity.update(cx, |_page, cx| {
                                                    render_detail_row(&item, ix, &tokens_copy, cx)
                                                })
                                            })
                                            .collect::<Vec<_>>()
                                    },
                                )
                                .w_full()
                                .h(px(68.0)),
                            )
                            .into_any_element()
                    };
                    d.child(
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
                                    .gap(px(6.0))
                                    .child(detail_filter_btn(
                                        "TimelineDetailFilterAll",
                                        format!("全部 {}", s_c + t_c + e_c + k_c),
                                        DetailFilter::All,
                                        cx,
                                    ))
                                    .child(detail_filter_btn(
                                        "TimelineDetailFilterSpeed",
                                        format!("变速 {s_c}"),
                                        DetailFilter::Speed,
                                        cx,
                                    ))
                                    .child(detail_filter_btn(
                                        "TimelineDetailFilterTransition",
                                        format!("转场 {t_c}"),
                                        DetailFilter::Transition,
                                        cx,
                                    ))
                                    .child(detail_filter_btn(
                                        "TimelineDetailFilterEffect",
                                        format!("特效 {e_c}"),
                                        DetailFilter::Effect,
                                        cx,
                                    ))
                                    .child(detail_filter_btn(
                                        "TimelineDetailFilterKeyframe",
                                        format!("关键帧 {k_c}"),
                                        DetailFilter::Keyframe,
                                        cx,
                                    )),
                            )
                            .child(list),
                    )
                }),
        );

        // 高级设置
        let advanced = Disclosure::new("TimelineAdvancedToggle", "高级设置", self.advanced_open)
            .on_toggle(cx.listener(|this, open: &bool, _, cx| {
                this.advanced_open = *open;
                cx.notify();
            }))
            .child(
                div()
                    .flex()
                    .flex_row()
                    .items_center()
                    .gap(px(space::SM))
                    .child(
                        div()
                            .w(px(96.0))
                            .text_size(px(font_size::LABEL))
                            .text_color(tokens.text.secondary)
                            .child("草稿根目录"),
                    )
                    .child(
                        div()
                            .flex_1()
                            .min_w_0()
                            .child(TextField::new("TimelineRootPathBox", &self.root_input)),
                    ),
            )
            .child(
                div()
                    .flex()
                    .flex_row()
                    .items_center()
                    .gap(px(space::SM))
                    .child(
                        div()
                            .w(px(96.0))
                            .text_size(px(font_size::LABEL))
                            .text_color(tokens.text.secondary)
                            .child("输出目录"),
                    )
                    .child(
                        div()
                            .flex_1()
                            .min_w_0()
                            .child(TextField::new("TimelineOutputPathBox", &self.output_input)),
                    )
                    .child(
                        Button::new("TimelinePickOutputButton", "选择目录")
                            .secondary()
                            .compact()
                            .icon(Icon::Folder)
                            .disabled(self.is_converting)
                            .on_click(cx.listener(|this, _, window, cx| {
                                this.pick_output_folder(window, cx);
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
                        div()
                            .w(px(96.0))
                            .text_size(px(font_size::LABEL))
                            .text_color(tokens.text.secondary)
                            .child("输出类型"),
                    )
                    .child(div().flex_1().min_w_0().max_w(px(300.0)).child(Select::new(
                        "TimelineOutputTypeBox",
                        &self.output_type_select,
                    ))),
            )
            .child(
                div()
                    .flex()
                    .flex_row()
                    .flex_wrap()
                    .items_center()
                    .gap(px(space::MD))
                    .child(
                        Switch::new(
                            "TimelineOpenAfterBox",
                            self.open_after,
                            "转换完成后打开输出目录",
                        )
                        .disabled(self.is_converting)
                        .on_change(cx.listener(
                            |this, next: &bool, _, cx| {
                                this.open_after = *next;
                                cx.notify();
                            },
                        )),
                    )
                    .child(
                        Switch::new(
                            "TimelineDetailsToggle",
                            self.convert_details,
                            "导出详细转换说明",
                        )
                        .disabled(self.is_converting)
                        .on_change(cx.listener(
                            |this, next: &bool, _, cx| {
                                this.convert_details = *next;
                                cx.notify();
                            },
                        )),
                    ),
            );

        // 底部操作栏
        let convert_label = if self.is_converting {
            "转换中…"
        } else {
            "转换所选时间线"
        };
        let cancel_label = if self.is_parsing {
            "取消解析"
        } else if self.is_converting && self.is_cancelling {
            "正在取消…"
        } else {
            "取消转换"
        };
        let notice_el = self
            .result_notice
            .as_ref()
            .filter(|(sev, _, _)| {
                !(matches!(sev, NoticeSeverity::Success) && self.done_output_path.is_some())
            })
            .map(|(sev, title, msg)| {
                div()
                    .id("TimelineNotice")
                    .test_support()
                    .accessibility_id("TimelineNotice")
                    .child(InlineNotice::new(*sev, title.clone(), msg.clone()))
            });

        let reveal_card_motion = !cx.reduce_motion();
        let done_card = self.done_output_path.as_ref().map(|path| {
            let card = Card::new().padding(8.0).child(
                div()
                    .flex()
                    .flex_row()
                    .items_center()
                    .justify_between()
                    .gap(px(space::SM))
                    .w_full()
                    .child(
                        div()
                            .flex()
                            .flex_col()
                            .gap(px(1.0))
                            .flex_1()
                            .min_w_0()
                            .child(
                                div()
                                    .flex()
                                    .flex_row()
                                    .items_center()
                                    .gap(px(6.0))
                                    .child(
                                        Icon::Success
                                            .element(14.0)
                                            .text_color(tokens.status.success),
                                    )
                                    .child(
                                        div()
                                            .text_size(px(font_size::COMPACT))
                                            .font_weight(FontWeight::SEMIBOLD)
                                            .text_color(tokens.text.primary)
                                            .child("已生成达芬奇 XML"),
                                    ),
                            )
                            .child(
                                div()
                                    .text_size(px(font_size::CAPTION))
                                    .line_height(px(16.0))
                                    .text_color(tokens.text.secondary)
                                    .whitespace_nowrap()
                                    .overflow_hidden()
                                    .child(path.clone()),
                            ),
                    )
                    .child(
                        div()
                            .flex()
                            .flex_row()
                            .items_center()
                            .flex_none()
                            .gap(px(space::SM))
                            .child(
                                Button::new("TimelineDoneOpenOutputButton", "打开输出目录")
                                    .primary()
                                    .compact()
                                    .icon(Icon::Folder)
                                    .on_click(cx.listener(|this, _, _, cx| {
                                        this.open_done_output(cx);
                                    })),
                            )
                            .child(
                                Button::new("TimelineCopyOutputButton", "复制输出路径")
                                    .secondary()
                                    .compact()
                                    .icon(Icon::Copy)
                                    .on_click(cx.listener(|this, _, _, cx| {
                                        this.copy_done_output(cx);
                                    })),
                            ),
                    ),
            );
            if reveal_card_motion {
                div()
                    .relative()
                    .w_full()
                    .child(card)
                    .with_animation(
                        ElementId::Name(
                            format!("TimelineDoneCardReveal-{}-{}", path, self.done_reveal_gen)
                                .into(),
                        ),
                        Animation::new(Duration::from_millis(350))
                            .with_easing(cubic_bezier(0.16, 1.0, 0.3, 1.0)),
                        |el, t| el.opacity(t).top(px((1.0 - t) * 8.0)),
                    )
                    .into_any_element()
            } else {
                card.into_any_element()
            }
        });

        let action_card = Card::new().padding(8.0).child(
            div()
                .flex()
                .flex_col()
                .gap(px(6.0))
                .w_full()
                .child(
                    div()
                        .flex()
                        .flex_row()
                        .items_end()
                        .justify_between()
                        .gap(px(space::MD))
                        .w_full()
                        .child(
                            div()
                                .flex()
                                .flex_col()
                                .gap(px(2.0))
                                .flex_1()
                                .min_w_0()
                                .child(
                                    div()
                                        .id("TimelineOutputPreviewText")
                                        .test_support()
                                        .accessibility_id("TimelineOutputPreviewText")
                                        .text_size(px(font_size::CAPTION))
                                        .line_height(px(16.0))
                                        .text_color(tokens.text.primary)
                                        .whitespace_nowrap()
                                        .overflow_hidden()
                                        .child(self.output_preview()),
                                )
                                .child(
                                    div()
                                        .id("TimelineStatusText")
                                        .test_support()
                                        .accessibility_id("TimelineStatusText")
                                        .text_size(px(font_size::CAPTION))
                                        .line_height(px(16.0))
                                        .text_color(tokens.text.secondary)
                                        .whitespace_nowrap()
                                        .overflow_hidden()
                                        .child(self.status_text.clone()),
                                ),
                        )
                        .child(
                            div()
                                .flex()
                                .flex_row()
                                .items_center()
                                .flex_none()
                                .gap(px(space::SM))
                                .child(
                                    Button::new("TimelineCancelButton", cancel_label)
                                        .secondary()
                                        .icon(Icon::Square)
                                        .busy(self.is_converting && self.is_cancelling)
                                        .disabled(if self.is_parsing {
                                            false
                                        } else {
                                            !self.is_converting || self.is_cancelling
                                        })
                                        .on_click(cx.listener(|this, _, _, cx| {
                                            this.cancel_conversion(cx);
                                        })),
                                )
                                .child(
                                    Button::new("TimelineConvertButton", convert_label)
                                        .cta()
                                        .icon(Icon::Play)
                                        .busy(self.is_converting)
                                        .disabled(
                                            self.is_converting
                                                || self.is_parsing
                                                || self.selected_draft.is_none(),
                                        )
                                        .on_click(cx.listener(|this, _, window, cx| {
                                            this.start_conversion(window, cx);
                                        })),
                                ),
                        ),
                )
                .when(
                    self.is_parsing || self.is_converting || self.progress.is_some(),
                    |d| {
                        d.child(div().w_full().child(ProgressLine::new(
                            "TimelineOperationProgress",
                            if self.is_converting || self.progress.is_some() {
                                self.progress
                            } else {
                                None
                            },
                        )))
                    },
                )
                .when_some(notice_el, |d, n| d.child(n))
                .when_some(done_card, |d, c| d.child(c)),
        );

        let header_actions = [
            Button::new("TimelineScanButton", "发现草稿")
                .compact()
                .icon(Icon::RefreshCw)
                .busy(self.is_scanning)
                .on_click(cx.listener(|this, _, window, cx| {
                    this.refresh_scan(true, window, cx);
                }))
                .into_any_element(),
            Button::new("TimelinePickRootButton", "选择目录")
                .secondary()
                .compact()
                .icon(Icon::Folder)
                .on_click(cx.listener(|this, _, window, cx| {
                    this.pick_root_folder(window, cx);
                }))
                .into_any_element(),
        ];

        let viewport_h = f32::from(window.viewport_size().height);
        let body_h = (viewport_h - 170.0).max(520.0);
        let row_h = (body_h - space::MD).max(320.0);

        div()
            .id("TimelinePage")
            .track_focus(&self.focus_handle)
            .test_support()
            .accessibility_id("TimelinePage")
            .w_full()
            .child(
                PageScaffold::new("时间线转换")
                    .badge(Badge::new(tag, tag_tone))
                    .insets(layout::TIMELINE_INSETS)
                    .actions(header_actions)
                    .body(move |width: WidthClass| {
                        let wide = width == WidthClass::Wide;
                        let draft_col = div()
                            .id("TimelineLeftScroll")
                            .w_full()
                            .when(wide, |d| {
                                d.w(px(288.0))
                                    .flex_shrink_0()
                                    .h(px(row_h))
                                    .overflow_y_scroll()
                            })
                            .child(draft_panel);
                        let right_scroll = div()
                            .id("TimelinePreviewScroll")
                            .flex()
                            .flex_col()
                            .gap(px(6.0))
                            .w_full()
                            .child(header_card)
                            .child(board_card)
                            .child(action_card)
                            .child(advanced);
                        let right_col = div()
                            .w_full()
                            .when(wide, |d| d.flex_1().min_w_0())
                            .child(right_scroll);
                        div()
                            .flex()
                            .w_full()
                            .when(wide, |d| d.flex_row().items_start().gap(px(12.0)))
                            .when(!wide, |d| d.flex_col().gap(px(12.0)))
                            .child(draft_col)
                            .child(right_col)
                    }),
            )
    }
}
