use crate::pages::PageId;
use crate::pages::sorter::page::{SorterPage, SorterViewMode};
use gpui_kit::{
    Context, ExternalPaths, FontWeight, InteractiveElement, IntoElement, ParentElement as _,
    Render, StatefulInteractiveElement, Styled as _, Window, div, prelude::FluentBuilder as _, px,
};
use mt_services::{CategorySlot, SorterMode};
use mt_ui::{
    ActiveTokens as _, Badge, BadgeTone, Button, Card, Checkbox, Disclosure, EmptyState, Icon,
    InlineNotice, NumberField, PageScaffold, PathField, ProgressLine, ScrollableElement as _,
    Segmented, Select, Switch, WidthClass, font_size, radius, space,
};
use std::collections::BTreeMap;

impl Render for SorterPage {
    fn render(&mut self, _window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let tokens = *cx.tokens();
        let busy = self.is_busy();
        let orientation_mode = self.mode != SorterMode::Extension;

        let header_actions = div()
            .flex()
            .flex_row()
            .flex_wrap()
            .items_center()
            .gap(px(space::SM))
            .when_some(self.last_run.as_ref(), |d, _| {
                d.child(
                    Button::new("SorterOpenMarkdownReportButton", "打开 MD 报告")
                        .compact()
                        .icon(Icon::FileText)
                        .on_click(cx.listener(|this, _, _, cx| this.open_report(false, cx))),
                )
                .child(
                    Button::new("SorterOpenJsonReportButton", "JSON 报告")
                        .compact()
                        .on_click(cx.listener(|this, _, _, cx| this.open_report(true, cx))),
                )
                .child(
                    Button::new("SorterCopyReportsButton", "复制报告路径")
                        .compact()
                        .icon(Icon::Copy)
                        .on_click(cx.listener(|this, _, _, cx| this.copy_report_paths(cx))),
                )
            });

        let section_label = |text: &'static str| {
            div()
                .text_size(px(font_size::LABEL))
                .font_weight(FontWeight::SEMIBOLD)
                .text_color(tokens.text.tertiary)
                .child(text)
        };
        let mode_hint = match self.mode {
            SorterMode::OrientationFast => {
                "同卷直接移动，拿不准的留在原地。撤销只恢复位置，不校验文件内容。"
            }
            SorterMode::OrientationAccurate => {
                "视频分横、竖、方版，图片按后缀。核验后归档原件，拿不准的留在原地。"
            }
            SorterMode::Extension => "图片、RAW 和视频按文件后缀归类",
        };

        // 左列配置与操作卡
        let config_card = Card::new().child(
            div()
                .flex()
                .flex_col()
                .gap(px(12.0))
                .child(
                    div()
                        .flex()
                        .flex_col()
                        .gap(px(6.0))
                        .child(section_label("目标目录"))
                        .child(
                            PathField::new("SorterRootPath", self.root_path.clone())
                                .placeholder("选择或拖入要整理的素材文件夹")
                                .disabled(busy)
                                .on_choose(
                                    "SorterPickFolderButton",
                                    "选择素材目录",
                                    cx.listener(|this, _, _, cx| this.pick_root_folder(cx)),
                                ),
                        ),
                )
                .child(
                    div()
                        .flex()
                        .flex_col()
                        .gap(px(7.0))
                        .child(section_label("分类方式"))
                        .child(Select::new("SorterModeSelector", &self.mode_select).disabled(busy))
                        .child(
                            div()
                                .text_size(px(font_size::CAPTION))
                                .text_color(tokens.text.secondary)
                                .child(mode_hint),
                        ),
                )
                .child(
                    div()
                        .flex()
                        .flex_col()
                        .gap(px(7.0))
                        .child(section_label("分组方式"))
                        .child(
                            Select::new("SorterGroupSelector", &self.group_select).disabled(busy),
                        ),
                )
                .child(
                    div()
                        .flex()
                        .flex_row()
                        .items_center()
                        .justify_between()
                        .gap(px(space::SM))
                        .child(
                            div()
                                .text_size(px(13.0))
                                .text_color(tokens.text.primary)
                                .child("校验通过后删除视频原件"),
                        )
                        .child(
                            Switch::new(
                                "SorterDeleteOriginalsCheck",
                                self.delete_originals_after_verify,
                                "",
                            )
                            .disabled(busy || !orientation_mode)
                            .on_change(cx.listener(
                                |this, v: &bool, _, cx| {
                                    this.delete_originals_after_verify = *v;
                                    cx.notify();
                                },
                            )),
                        ),
                )
                .child(
                    Disclosure::new("SorterAdvancedExpander", "高级设置", self.advanced_open)
                        .on_toggle(cx.listener(|this, open: &bool, _, cx| {
                            this.advanced_open = *open;
                            cx.notify();
                        }))
                        .child(
                            div()
                                .flex()
                                .flex_col()
                                .gap(px(10.0))
                                .child(
                                    div()
                                        .flex()
                                        .flex_row()
                                        .items_center()
                                        .justify_between()
                                        .gap(px(space::SM))
                                        .child(
                                            div()
                                                .text_size(px(13.0))
                                                .text_color(tokens.text.primary)
                                                .child("方向识别并发数"),
                                        )
                                        .child(
                                            NumberField::new(
                                                "SorterWorkersInput",
                                                self.workers,
                                                1.0,
                                                16.0,
                                                1.0,
                                            )
                                            .unit(" 线程")
                                            .disabled(busy)
                                            .on_change(cx.listener(|this, v: &f64, _, cx| {
                                                this.workers = *v;
                                                cx.notify();
                                            })),
                                        ),
                                )
                                .when(self.mode == SorterMode::OrientationAccurate, |d| {
                                    d.child(
                                        div()
                                            .flex()
                                            .flex_row()
                                            .items_center()
                                            .justify_between()
                                            .gap(px(space::SM))
                                            .child(
                                                div()
                                                    .text_size(px(13.0))
                                                    .text_color(tokens.text.primary)
                                                    .child("ONNX DirectML GPU 加速"),
                                            )
                                            .child(
                                                Switch::new(
                                                    "SorterDirectMlSwitch",
                                                    self.enable_direct_ml,
                                                    "",
                                                )
                                                .disabled(busy)
                                                .on_change(cx.listener(|this, v: &bool, _, cx| {
                                                    this.enable_direct_ml = *v;
                                                    cx.notify();
                                                })),
                                            ),
                                    )
                                })
                                .child(
                                    Checkbox::new(
                                        "SorterOpenOutputCheck",
                                        self.open_output_after_sort,
                                        "整理完成后打开目录",
                                    )
                                    .disabled(busy)
                                    .on_change(cx.listener(
                                        |this, v: &bool, _, cx| {
                                            this.open_output_after_sort = *v;
                                            cx.notify();
                                        },
                                    )),
                                ),
                        ),
                )
                .when(busy || self.progress.is_some(), |d| {
                    d.child(ProgressLine::new("SorterOperationProgress", self.progress))
                })
                .child(
                    div()
                        .id("SorterStatus")
                        .text_size(px(font_size::CAPTION))
                        .text_color(tokens.text.secondary)
                        .child(self.status_text.clone()),
                )
                .child(
                    div()
                        .flex()
                        .flex_col()
                        .gap(px(8.0))
                        .child(
                            Button::new("SorterScanButton", "扫描预览")
                                .secondary()
                                .full_width()
                                .icon(Icon::Search)
                                .busy(self.is_scanning)
                                .disabled(busy || self.root_path.is_empty())
                                .on_click(cx.listener(|this, _, window, cx| {
                                    this.scan_directory(window, cx);
                                })),
                        )
                        .child(
                            Button::new("SorterStartButton", "开始整理")
                                .cta()
                                .full_width()
                                .icon(Icon::Sorter)
                                .busy(self.is_sorting)
                                .disabled(busy || self.scan_result.is_none())
                                .on_click(cx.listener(|this, _, window, cx| {
                                    this.execute_sort(window, cx);
                                })),
                        )
                        .when(busy, |d| {
                            d.child(
                                Button::new("SorterCancelButton", "取消")
                                    .secondary()
                                    .full_width()
                                    .on_click(cx.listener(|this, _, _, cx| {
                                        this.cancel_active(cx);
                                    })),
                            )
                        }),
                ),
        );

        // 一键撤销条
        let undo_card = if self.undo_manifest_path.is_some() {
            Some(
                Card::new().child(
                    div()
                        .id("SorterUndoBar")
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
                                .child(Badge::new(
                                    if self.undo_available {
                                        "可撤销最近一次整理"
                                    } else {
                                        "撤销不可用"
                                    },
                                    if self.undo_available {
                                        BadgeTone::Accent
                                    } else {
                                        BadgeTone::Neutral
                                    },
                                ))
                                .child(
                                    div()
                                        .id("SorterUndoHint")
                                        .text_size(px(font_size::CAPTION))
                                        .text_color(tokens.text.secondary)
                                        .child(self.undo_hint.clone()),
                                ),
                        )
                        .child(
                            Button::new("SorterUndoButton", "一键撤销整理")
                                .danger()
                                .icon(Icon::Undo)
                                .busy(self.is_undoing)
                                .disabled(!self.undo_available || busy)
                                .on_click(cx.listener(|this, _, window, cx| {
                                    this.request_undo(window, cx);
                                })),
                        ),
                ),
            )
        } else {
            None
        };

        // T9 五槽分类比例条 + 筛选芯片 + 预览明细
        let results_card = if let Some(scan) = &self.scan_result {
            let total = scan.counts.total().max(1);
            let slots = [
                (
                    CategorySlot::Horizontal,
                    "SorterFilterHorizontal",
                    tokens.category.horizontal,
                ),
                (
                    CategorySlot::Vertical,
                    "SorterFilterVertical",
                    tokens.category.vertical,
                ),
                (
                    CategorySlot::Square,
                    "SorterFilterSquare",
                    tokens.category.square,
                ),
                (
                    CategorySlot::Image,
                    "SorterFilterImage",
                    tokens.category.image,
                ),
                (
                    CategorySlot::Review,
                    "SorterFilterReview",
                    tokens.category.review,
                ),
            ];

            // 比例条
            let mut share_bar = div()
                .w_full()
                .h(px(10.0))
                .rounded_full()
                .overflow_hidden()
                .bg(tokens.surface.recessed)
                .flex()
                .flex_row();
            for (slot, _, color) in slots {
                let count = scan.counts.for_slot(slot);
                if count > 0 {
                    let frac = count as f32 / total as f32;
                    share_bar = share_bar.child(div().h_full().flex_grow(frac.max(0.02)).bg(color));
                }
            }

            // T9 五槽筛选按钮
            let mut filter_row = div()
                .flex()
                .flex_row()
                .flex_wrap()
                .items_center()
                .gap(px(space::SM));
            for (slot, elem_id, color) in slots {
                let count = scan.counts.for_slot(slot);
                let active = self.active_slot_filter == Some(slot);
                let label = format!("{} ({count})", slot.label(orientation_mode));
                filter_row = filter_row.child(
                    div()
                        .id(elem_id)
                        .px(px(10.0))
                        .py(px(6.0))
                        .rounded(px(radius::CONTROL))
                        .bg(if active {
                            tokens.accent.subtle
                        } else {
                            tokens.surface.inset
                        })
                        .border_1()
                        .border_color(if active {
                            tokens.accent.base
                        } else {
                            tokens.border.normal
                        })
                        .cursor_pointer()
                        .flex()
                        .flex_row()
                        .items_center()
                        .gap(px(6.0))
                        .on_click(cx.listener(move |this, _, _, cx| {
                            this.active_slot_filter = if this.active_slot_filter == Some(slot) {
                                None
                            } else {
                                Some(slot)
                            };
                            cx.notify();
                        }))
                        .child(div().w(px(8.0)).h(px(8.0)).rounded_full().bg(color))
                        .child(
                            div()
                                .text_size(px(font_size::CAPTION))
                                .text_color(tokens.text.primary)
                                .child(label),
                        ),
                );
            }

            let view_idx = match self.view_mode {
                SorterViewMode::Grouped => 0,
                SorterViewMode::Flat => 1,
            };

            let filtered: Vec<&mt_services::SorterFileItem> = scan
                .items
                .iter()
                .filter(|it| self.active_slot_filter.is_none_or(|slot| it.slot == slot))
                .collect();

            let mut list_body = div()
                .id("SorterScanGroups")
                .max_h(px(360.0))
                .overflow_y_scrollbar()
                .flex()
                .flex_col()
                .gap(px(6.0));

            if filtered.is_empty() {
                list_body = list_body.child(
                    div()
                        .py(px(16.0))
                        .text_center()
                        .text_size(px(font_size::CAPTION))
                        .text_color(tokens.text.tertiary)
                        .child("当前分类筛选下无素材条目。"),
                );
            } else if self.view_mode == SorterViewMode::Grouped {
                let mut grouped: BTreeMap<String, Vec<&mt_services::SorterFileItem>> =
                    BTreeMap::new();
                for it in filtered {
                    grouped.entry(it.group_name.clone()).or_default().push(it);
                }
                for (g_idx, (group_name, members)) in grouped.into_iter().enumerate() {
                    let mut group_col = div()
                        .id(("sorter-group", g_idx))
                        .p(px(10.0))
                        .rounded(px(radius::CONTROL))
                        .bg(tokens.surface.inset)
                        .border_1()
                        .border_color(tokens.border.subtle)
                        .flex()
                        .flex_col()
                        .gap(px(4.0))
                        .child(
                            div()
                                .flex()
                                .flex_row()
                                .items_center()
                                .justify_between()
                                .child(
                                    div()
                                        .font_weight(FontWeight::SEMIBOLD)
                                        .text_size(px(font_size::BODY))
                                        .child(group_name),
                                )
                                .child(Badge::new(
                                    format!("{} 项", members.len()),
                                    BadgeTone::Neutral,
                                )),
                        );
                    for (m_idx, it) in members.into_iter().take(40).enumerate() {
                        let meta = if it.width > 0 && it.height > 0 {
                            format!(
                                "{}×{} · {}",
                                it.width,
                                it.height,
                                it.slot.label(orientation_mode)
                            )
                        } else {
                            it.slot.label(orientation_mode).to_string()
                        };
                        group_col = group_col.child(
                            div()
                                .id(("sorter-gitem", g_idx * 1000 + m_idx))
                                .flex()
                                .flex_row()
                                .items_center()
                                .justify_between()
                                .gap(px(space::SM))
                                .child(
                                    div()
                                        .truncate()
                                        .text_size(px(font_size::CAPTION))
                                        .text_color(tokens.text.primary)
                                        .child(it.file_name.clone()),
                                )
                                .child(
                                    div()
                                        .text_size(px(font_size::CAPTION))
                                        .text_color(tokens.text.tertiary)
                                        .child(meta),
                                ),
                        );
                    }
                    list_body = list_body.child(group_col);
                }
            } else {
                for (idx, it) in filtered.into_iter().take(200).enumerate() {
                    let badge_tone = if it.organized {
                        BadgeTone::Success
                    } else if it.slot == CategorySlot::Review {
                        BadgeTone::Warning
                    } else {
                        BadgeTone::Neutral
                    };
                    list_body = list_body.child(
                        div()
                            .id(("sorter-flat", idx))
                            .px(px(10.0))
                            .py(px(6.0))
                            .rounded(px(radius::CONTROL))
                            .bg(tokens.surface.inset)
                            .border_1()
                            .border_color(tokens.border.subtle)
                            .flex()
                            .flex_row()
                            .items_center()
                            .justify_between()
                            .gap(px(space::SM))
                            .child(
                                div()
                                    .flex_1()
                                    .min_w_0()
                                    .truncate()
                                    .text_size(px(font_size::BODY))
                                    .child(it.file_name.clone()),
                            )
                            .child(
                                div()
                                    .flex()
                                    .flex_row()
                                    .items_center()
                                    .gap(px(space::SM))
                                    .child(
                                        div()
                                            .text_size(px(font_size::CAPTION))
                                            .text_color(tokens.text.tertiary)
                                            .child(it.probe_source.clone()),
                                    )
                                    .child(Badge::new(it.slot.label(orientation_mode), badge_tone)),
                            ),
                    );
                }
            }

            Card::new().child(
                div()
                    .flex()
                    .flex_col()
                    .gap(px(space::MD))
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
                                    .text_size(px(font_size::CARD_TITLE))
                                    .font_weight(FontWeight::SEMIBOLD)
                                    .child(format!("分类分布与预览（共 {} 项）", scan.items.len())),
                            )
                            .child(
                                Segmented::new(
                                    "SorterViewModeSelector",
                                    ["分组视图", "平铺列表"],
                                    view_idx,
                                )
                                .on_change(cx.listener(
                                    |this, idx: &usize, _, cx| {
                                        this.view_mode = if *idx == 1 {
                                            SorterViewMode::Flat
                                        } else {
                                            SorterViewMode::Grouped
                                        };
                                        cx.notify();
                                    },
                                )),
                            ),
                    )
                    .child(share_bar)
                    .child(filter_row)
                    .child(list_body),
            )
        } else {
            Card::new().child(EmptyState::new(
                Icon::Sorter,
                "拖入或选择素材文件夹开始整理",
                "支持按扩展名分类、容器头极速横竖屏分拣与 ONNX AI 真实画面朝向识别，支持一键撤销",
            ))
        };

        let notice_el = self
            .status_notice
            .as_ref()
            .map(|(sev, title, msg)| InlineNotice::new(*sev, title.clone(), msg.clone()));

        let focus_handle = self.focus_handle.clone();
        div()
            .id("SorterPage")
            .track_focus(&focus_handle)
            .size_full()
            .overflow_y_scrollbar()
            // M16：真实拖放经过时高亮投放区（原版 EmptyDropHighlight 180ms 高亮，这里用静态强调态）。
            .drag_over::<ExternalPaths>(move |s, _, _, _| {
                s.border_2()
                    .border_color(tokens.accent.base)
                    .bg(tokens.accent.subtle.opacity(0.35))
            })
            .on_drop(cx.listener(|this, paths: &ExternalPaths, _, cx| {
                this.handle_dropped_paths(paths.paths(), cx);
            }))
            .child(
                PageScaffold::new("素材整理")
                    .insets(PageId::Sorter.insets())
                    .actions([header_actions.into_any_element()])
                    .body(move |width: WidthClass| {
                        let columns = if width == WidthClass::Wide {
                            div()
                                .flex()
                                .flex_row()
                                .items_start()
                                .gap(px(12.0))
                                .child(
                                    div()
                                        .w(px(308.0))
                                        .flex_shrink_0()
                                        .flex()
                                        .flex_col()
                                        .gap(px(12.0))
                                        .child(config_card),
                                )
                                .child(
                                    div()
                                        .flex_1()
                                        .min_w_0()
                                        .flex()
                                        .flex_col()
                                        .gap(px(12.0))
                                        .when_some(undo_card, |d, u| d.child(u))
                                        .child(results_card),
                                )
                        } else {
                            div()
                                .flex()
                                .flex_col()
                                .gap(px(12.0))
                                .child(config_card)
                                .when_some(undo_card, |d, u| d.child(u))
                                .child(results_card)
                        };
                        div()
                            .flex()
                            .flex_col()
                            .gap(px(12.0))
                            .when_some(notice_el, |d, n| d.child(n))
                            .child(columns)
                    }),
            )
    }
}
