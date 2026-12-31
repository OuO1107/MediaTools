use crate::pages::format_convert::page::{FormatConvertPage, FormatItemStatus, QueueItem};
use gpui_kit::{
    AnyElement, Context, FontWeight, IntoElement, ParentElement as _, SharedString, Styled as _,
    div, prelude::FluentBuilder as _, px,
};
use mt_contract::format::{FormatConvertHistoryEntry, FormatMediaCategory};
use mt_ui::{
    ActiveTokens as _, Badge, BadgeTone, Icon, IconButton, ProgressLine, Select, font_size, radius,
    space,
};

fn category_icon(cat: FormatMediaCategory) -> Icon {
    match cat {
        FormatMediaCategory::Audio => Icon::Music,
        FormatMediaCategory::Video => Icon::Video,
        FormatMediaCategory::Image => Icon::Image,
        FormatMediaCategory::EncryptedMusic => Icon::Lock,
    }
}

fn format_bytes(bytes: u64) -> String {
    if bytes == 0 {
        return String::new();
    }
    const KB: f64 = 1024.0;
    const MB: f64 = KB * 1024.0;
    const GB: f64 = MB * 1024.0;
    let b = bytes as f64;
    if b >= GB {
        format!("{:.2} GB", b / GB)
    } else if b >= MB {
        format!("{:.1} MB", b / MB)
    } else if b >= KB {
        format!("{:.0} KB", b / KB)
    } else {
        format!("{bytes} B")
    }
}

pub fn render_queue_row(
    item: &QueueItem,
    is_converting: bool,
    cx: &mut Context<FormatConvertPage>,
) -> AnyElement {
    let tokens = *cx.tokens();
    let item_id = item.id.clone();
    let output_path = item.output_path.clone();

    let (status_label, status_tone) = match item.status {
        FormatItemStatus::Pending => {
            if item.needs_transcode {
                ("将重编码", BadgeTone::Warning)
            } else {
                ("等待中", BadgeTone::Neutral)
            }
        }
        // T5 定版：「转换中」使用 BadgeTone::Info（对应 notice.info_icon）
        FormatItemStatus::Converting => ("转换中", BadgeTone::Info),
        FormatItemStatus::Done => ("已完成", BadgeTone::Success),
        FormatItemStatus::Failed => ("失败", BadgeTone::Error),
        FormatItemStatus::Cancelled => ("已取消", BadgeTone::Neutral),
    };

    let size_text = format_bytes(item.file_bytes);
    let sub_line = if !item.error_message.is_empty() {
        item.error_message.clone()
    } else if !item.stage_text.is_empty() && item.status != FormatItemStatus::Pending {
        item.stage_text.clone()
    } else if !size_text.is_empty() {
        format!("{} · {}", item.source_badge, size_text)
    } else {
        item.source_badge.clone()
    };

    let select_id: SharedString = format!("FormatItemTarget-{}", item.id).into();
    let cancel_id: SharedString = format!("FormatItemCancel-{}", item.id).into();
    let open_id: SharedString = format!("FormatItemOpen-{}", item.id).into();
    let remove_id: SharedString = format!("FormatItemRemove-{}", item.id).into();
    let progress_id: SharedString = format!("FormatItemProgress-{}", item.id).into();

    let id_for_cancel = item_id.clone();
    let id_for_remove = item_id.clone();
    let out_for_open = output_path.clone();

    let mut actions = div().flex().flex_row().items_center().gap(px(4.0));
    if item.status == FormatItemStatus::Converting {
        actions = actions.child(
            IconButton::new(cancel_id, Icon::Close, "取消该项")
                .ghost()
                .on_click(cx.listener(move |this, _, _, cx| {
                    this.cancel_item(&id_for_cancel, cx);
                })),
        );
    } else {
        if item.status == FormatItemStatus::Done && !out_for_open.is_empty() {
            actions = actions.child(
                IconButton::new(open_id, Icon::ExternalLink, "在资源管理器中定位输出文件")
                    .ghost()
                    .on_click(cx.listener(move |this, _, _, cx| {
                        this.open_item_output(&out_for_open, cx);
                    })),
            );
        }
        actions = actions.child(
            IconButton::new(remove_id, Icon::Trash, "移出队列")
                .ghost()
                .disabled(is_converting)
                .on_click(cx.listener(move |this, _, _, cx| {
                    this.remove_item(&id_for_remove, cx);
                })),
        );
    }

    let show_progress = item.status == FormatItemStatus::Converting;

    div()
        .w_full()
        .h_full()
        .px(px(14.0))
        .py(px(8.0))
        .border_b_1()
        .border_color(tokens.border.subtle)
        .flex()
        .flex_col()
        .justify_center()
        .gap(px(6.0))
        .child(
            div()
                .w_full()
                .flex()
                .flex_row()
                .items_center()
                .gap(px(10.0))
                .child(
                    div()
                        .flex()
                        .items_center()
                        .justify_center()
                        .flex_shrink_0()
                        .w(px(32.0))
                        .h(px(32.0))
                        .rounded(px(radius::CONTROL))
                        .bg(tokens.surface.inset)
                        .border_1()
                        .border_color(tokens.border.subtle)
                        .child(
                            category_icon(item.category)
                                .element(15.0)
                                .text_color(tokens.text.secondary),
                        ),
                )
                .child(
                    div()
                        .flex_1()
                        .min_w_0()
                        .flex()
                        .flex_col()
                        .gap(px(2.0))
                        .child(
                            div()
                                .w_full()
                                .overflow_hidden()
                                .text_ellipsis()
                                .whitespace_nowrap()
                                .text_size(px(font_size::BODY))
                                .font_weight(FontWeight::MEDIUM)
                                .text_color(tokens.text.primary)
                                .child(item.file_name.clone()),
                        )
                        .child(
                            div()
                                .w_full()
                                .overflow_hidden()
                                .text_ellipsis()
                                .whitespace_nowrap()
                                .text_size(px(font_size::CAPTION))
                                .text_color(if item.status == FormatItemStatus::Failed {
                                    tokens.status.error
                                } else {
                                    tokens.text.tertiary
                                })
                                .child(sub_line),
                        ),
                )
                .child(Badge::new(item.source_badge.clone(), BadgeTone::Neutral))
                .child(
                    div()
                        .w(px(172.0))
                        .flex_shrink_0()
                        .child(Select::new(select_id, &item.target_select).disabled(
                            is_converting || item.status == FormatItemStatus::Converting,
                        )),
                )
                .child(Badge::new(status_label, status_tone))
                .child(actions),
        )
        .when(show_progress, |d| {
            d.child(ProgressLine::new(progress_id, Some(item.progress as f32)))
        })
        .into_any_element()
}

pub fn render_history_row(
    entry: &FormatConvertHistoryEntry,
    idx: usize,
    is_converting: bool,
    cx: &mut Context<FormatConvertPage>,
) -> AnyElement {
    let tokens = *cx.tokens();
    let entry_id = entry.id.clone();
    let source_path = entry.source_path.clone();
    let output_path = entry.output_path.clone();

    let open_id: SharedString = if idx == 0 {
        "FormatHistoryOpenOutput".into()
    } else {
        format!("FormatHistoryOpenOutput-{idx}").into()
    };
    let requeue_id: SharedString = if idx == 0 {
        "FormatHistoryRequeue".into()
    } else {
        format!("FormatHistoryRequeue-{idx}").into()
    };
    let delete_id: SharedString = if idx == 0 {
        "FormatHistoryDelete".into()
    } else {
        format!("FormatHistoryDelete-{idx}").into()
    };

    let size_text = if entry.output_bytes > 0 {
        format!(" · {}", format_bytes(entry.output_bytes as u64))
    } else {
        String::new()
    };
    let detail = format!(
        "{} → {} · {}{}",
        entry.source_format_badge, entry.target_label, entry.summary, size_text
    );

    div()
        .w_full()
        .px(px(12.0))
        .py(px(8.0))
        .border_b_1()
        .border_color(tokens.border.subtle)
        .flex()
        .flex_row()
        .items_center()
        .gap(px(space::SM))
        .child(
            category_icon(entry.category)
                .element(14.0)
                .text_color(tokens.text.tertiary),
        )
        .child(
            div()
                .flex_1()
                .min_w_0()
                .flex()
                .flex_col()
                .gap(px(2.0))
                .child(
                    div()
                        .w_full()
                        .overflow_hidden()
                        .text_ellipsis()
                        .whitespace_nowrap()
                        .text_size(px(font_size::COMPACT))
                        .font_weight(FontWeight::MEDIUM)
                        .text_color(tokens.text.primary)
                        .child(entry.file_name.clone()),
                )
                .child(
                    div()
                        .w_full()
                        .overflow_hidden()
                        .text_ellipsis()
                        .whitespace_nowrap()
                        .text_size(px(font_size::CAPTION))
                        .text_color(tokens.text.tertiary)
                        .child(detail),
                ),
        )
        .child(Badge::new(
            if entry.succeeded { "成功" } else { "失败" },
            if entry.succeeded {
                BadgeTone::Success
            } else {
                BadgeTone::Error
            },
        ))
        .child(
            div()
                .flex()
                .flex_row()
                .items_center()
                .gap(px(4.0))
                .when(entry.succeeded && !output_path.is_empty(), |d| {
                    let out = output_path.clone();
                    d.child(
                        IconButton::new(open_id, Icon::ExternalLink, "定位输出文件")
                            .ghost()
                            .on_click(cx.listener(move |this, _, _, cx| {
                                this.open_item_output(&out, cx);
                            })),
                    )
                })
                .child(
                    IconButton::new(requeue_id, Icon::RotateCcw, "重新加入队列")
                        .ghost()
                        .disabled(is_converting)
                        .on_click(cx.listener(move |this, _, window, cx| {
                            this.requeue_history_entry(source_path.clone(), window, cx);
                        })),
                )
                .child(
                    IconButton::new(delete_id, Icon::Trash, "删除该条记录")
                        .ghost()
                        .on_click(cx.listener(move |this, _, _, cx| {
                            this.delete_history_entry(&entry_id, cx);
                        })),
                ),
        )
        .into_any_element()
}
