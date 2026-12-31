use crate::app_state::AppState;
use crate::pages::format_convert::page::{FormatConvertPage, FormatFilter};
use crate::pages::format_convert::rows::{render_history_row, render_queue_row};
use crate::pages::{NavParam, PageId};
use gpui_kit::{
    Context, CursorStyle, ExternalPaths, FontWeight, InteractiveElement, IntoElement,
    ParentElement as _, Render, Role, StatefulInteractiveElement, Styled as _, TestSupportExt as _,
    Window, div, prelude::FluentBuilder as _, px,
};
use mt_services::FormatPresetKind;
use mt_ui::{
    ActiveTokens as _, Badge, BadgeTone, Button, Card, Checkbox, EmptyState, Icon, InlineNotice,
    NoticeSeverity, PageScaffold, PathField, QueueList, font_size, layout, radius, space,
};

impl Render for FormatConvertPage {
    fn render(&mut self, _: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let tokens = *cx.tokens();
        let (all_c, audio_c, video_c, image_c, enc_c) = self.category_counts();
        let filtered_indices = self.filtered_indices();
        let failed_c = self.failed_count();
        let actionable_c = self.actionable_count();
        let is_converting = self.is_converting;
        let is_cancelling = self.is_cancelling;
        let is_scanning = self.is_scanning;
        let has_items = !self.items.is_empty();
        let filter = self.filter;
        let open_after = self.open_after;
        let output_dir = self.output_dir.clone();

        let ffmpeg_notice = self.ffmpeg_missing.then(|| {
            div()
                .id("FormatConvertFfmpegMissing")
                .test_support()
                .accessibility_id("FormatConvertFfmpegMissing")
                .child(
                    InlineNotice::new(
                        NoticeSeverity::Warning,
                        "未检测到 FFmpeg",
                        "音视频、图片转换与加密音乐二次转码需要 FFmpeg（纯加密音乐原样还原可直接使用）。",
                    )
                    .action(
                        Button::new("FormatConvertGoTools", "前往设置下载")
                            .compact()
                            .on_click(|_, window, cx| {
                                AppState::navigate(
                                    PageId::Settings,
                                    Some(NavParam::Section("tools".into())),
                                    window,
                                    cx,
                                );
                            }),
                    ),
                )
        });

        let status_notice = self
            .status_banner
            .as_ref()
            .map(|(sev, title, msg)| InlineNotice::new(*sev, title.clone(), msg.clone()));

        let drop_title = if has_items {
            "继续拖入文件或文件夹加入队列"
        } else {
            "拖入文件或整个文件夹到这里，点击可直接选择"
        };
        let drop_zone = div()
            .id("FormatConvertDropZone")
            .test_support()
            .role(Role::Region)
            .accessibility_id("FormatConvertDropZone")
            .aria_label(drop_title)
            .w_full()
            .rounded(px(radius::CARD))
            .bg(tokens.surface.inset)
            .border_1()
            .border_color(tokens.border.strong)
            .px(px(16.0))
            .py(px(12.0))
            .flex()
            .flex_row()
            .items_center()
            .gap(px(14.0))
            .when(is_converting, |d| d.opacity(0.45))
            .when(!is_converting, |d| {
                d.cursor(CursorStyle::PointingHand)
                    .hover(move |s| s.bg(tokens.surface.card))
                    .drag_over::<ExternalPaths>(move |s, _, _, _| {
                        s.border_2()
                            .border_color(tokens.accent.base)
                            .bg(tokens.accent.subtle)
                    })
                    .on_drop(cx.listener(
                        |this, paths: &ExternalPaths, window, cx| {
                            this.enqueue_paths(paths.paths().to_vec(), window, cx);
                        },
                    ))
            })
            .child(
                div()
                    .size(px(40.0))
                    .flex_shrink_0()
                    .flex()
                    .items_center()
                    .justify_center()
                    .rounded(px(10.0))
                    .bg(tokens.surface.card)
                    .border_1()
                    .border_color(tokens.border.normal)
                    .child(Icon::Upload.element(18.0).text_color(tokens.accent.base)),
            )
            .child(
                div()
                    .flex()
                    .flex_col()
                    .gap(px(2.0))
                    .flex_1()
                    .min_w_0()
                    .child(
                        div()
                            .truncate()
                            .text_size(px(13.5))
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(tokens.text.primary)
                            .child(drop_title),
                    )
                    .child(
                        div()
                            .truncate()
                            .text_size(px(11.5))
                            .text_color(tokens.text.tertiary)
                            .child(
                                "音频 (MP3/WAV/FLAC/AAC/OGG) · 视频 (MP4/MOV/MKV/WebM) · 图片 (JPG/PNG/WebP) · 加密音乐 (网易云/QQ/酷狗/酷我)",
                            ),
                    ),
            )
            .child(
                div()
                    .flex()
                    .flex_row()
                    .items_center()
                    .gap(px(6.0))
                    .flex_shrink_0()
                    .child(
                        Button::new("FormatConvertPickFiles", "选择文件")
                            .compact()
                            .disabled(is_converting)
                            .on_click(cx.listener(|this, _, window, cx| {
                                this.pick_files(window, cx);
                            })),
                    )
                    .child(
                        Button::new("FormatConvertPickFolder", "选择文件夹")
                            .compact()
                            .disabled(is_converting)
                            .on_click(cx.listener(|this, _, window, cx| {
                                this.pick_folder(window, cx);
                            })),
                    ),
            );

        let filter_btn =
            |id: &'static str, label: String, target: FormatFilter, cx: &mut Context<Self>| {
                let active = filter == target;
                let btn = Button::new(id, label).on_click(cx.listener(move |this, _, _, cx| {
                    this.set_filter(target, cx);
                }));
                if active { btn.primary() } else { btn.compact() }
            };

        let filter_and_preset_bar = div()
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
                    .child(filter_btn(
                        "FormatFilterAll",
                        format!("全部 ({all_c})"),
                        FormatFilter::All,
                        cx,
                    ))
                    .child(filter_btn(
                        "FormatFilterAudio",
                        format!("音频 ({audio_c})"),
                        FormatFilter::Audio,
                        cx,
                    ))
                    .child(filter_btn(
                        "FormatFilterVideo",
                        format!("视频 ({video_c})"),
                        FormatFilter::Video,
                        cx,
                    ))
                    .child(filter_btn(
                        "FormatFilterImage",
                        format!("图片 ({image_c})"),
                        FormatFilter::Image,
                        cx,
                    ))
                    .child(filter_btn(
                        "FormatFilterEncrypted",
                        format!("加密音乐 ({enc_c})"),
                        FormatFilter::Encrypted,
                        cx,
                    )),
            )
            .child(
                div()
                    .flex()
                    .flex_row()
                    .flex_wrap()
                    .items_center()
                    .gap(px(6.0))
                    .child(
                        div()
                            .text_size(px(font_size::CAPTION))
                            .text_color(tokens.text.tertiary)
                            .pr(px(4.0))
                            .child("批量预设："),
                    )
                    .child(
                        Button::new("FormatPresetAllLossless", "全部无损")
                            .compact()
                            .disabled(!has_items || is_converting)
                            .on_click(cx.listener(|this, _, window, cx| {
                                this.apply_preset(FormatPresetKind::AllLossless, window, cx);
                            })),
                    )
                    .child(
                        Button::new("FormatPresetExtractMp3", "提取 MP3")
                            .compact()
                            .disabled(video_c == 0 || is_converting)
                            .on_click(cx.listener(|this, _, window, cx| {
                                this.apply_preset(FormatPresetKind::ExtractAudioMp3, window, cx);
                            })),
                    )
                    .child(
                        Button::new("FormatPresetExtractFlac", "提取 FLAC")
                            .compact()
                            .disabled(video_c == 0 || is_converting)
                            .on_click(cx.listener(|this, _, window, cx| {
                                this.apply_preset(FormatPresetKind::ExtractAudioFlac, window, cx);
                            })),
                    )
                    .child(
                        Button::new("FormatPresetVideoMp4", "视频转 MP4")
                            .compact()
                            .disabled(video_c == 0 || is_converting)
                            .on_click(cx.listener(|this, _, window, cx| {
                                this.apply_preset(FormatPresetKind::VideoToMp4, window, cx);
                            })),
                    )
                    .child(
                        Button::new("FormatPresetImagePng", "图片转 PNG")
                            .compact()
                            .disabled(image_c == 0 || is_converting)
                            .on_click(cx.listener(|this, _, window, cx| {
                                this.apply_preset(FormatPresetKind::ImageToPng, window, cx);
                            })),
                    ),
            );

        let entity = cx.entity().clone();
        let row_count = filtered_indices.len();
        let list_height = ((row_count.clamp(1, 6) as f32) * 72.0).max(160.0);
        let queue_list = QueueList::new(
            "FormatConvertQueueList",
            row_count,
            72.0,
            move |visible_idx, _, cx| {
                let real_idx = filtered_indices.get(visible_idx).copied().unwrap_or(0);
                entity.update(cx, |page, cx| {
                    if let Some(item) = page.items.get(real_idx) {
                        render_queue_row(item, page.is_converting, cx)
                    } else {
                        div().into_any_element()
                    }
                })
            },
        )
        .height(list_height)
        .scroll_handle(self.scroll_handle.clone())
        .empty(EmptyState::new(
            Icon::FormatConvert,
            if has_items {
                "当前筛选下没有文件"
            } else {
                "队列为空"
            },
            if has_items {
                "切换上方分类筛选查看其它已添加的文件。"
            } else {
                "支持拖入音视频、图片或加密音乐，批量无损转换并记录历史。"
            },
        ));

        let start_label = if is_converting {
            if is_cancelling {
                "正在取消…"
            } else {
                "停止转换"
            }
        } else if failed_c > 0 && actionable_c == failed_c {
            "重试失败项"
        } else {
            "开始转换"
        };

        let bottom_bar = Card::new().child(
            div()
                .flex()
                .flex_col()
                .gap(px(12.0))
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
                                .child("输出目录"),
                        )
                        .child(
                            div().flex_1().min_w(px(260.0)).child(
                                PathField::new("FormatConvertOutputDir", output_dir)
                                    .disabled(is_converting)
                                    .on_choose(
                                        "FormatConvertChooseOutputDir",
                                        "选择目录",
                                        cx.listener(|this, _, window, cx| {
                                            this.choose_output_dir(window, cx);
                                        }),
                                    )
                                    .on_open(
                                        "FormatConvertOpenOutputDir",
                                        cx.listener(|this, _, _, cx| {
                                            this.open_output_dir(cx);
                                        }),
                                    )
                                    .on_reset(
                                        "FormatConvertResetOutputDir",
                                        cx.listener(|this, _, _, cx| {
                                            this.set_output_dir(String::new(), cx);
                                        }),
                                    ),
                            ),
                        ),
                )
                .child(
                    div()
                        .flex()
                        .flex_row()
                        .flex_wrap()
                        .items_center()
                        .justify_between()
                        .gap(px(space::SM))
                        .child(
                            Checkbox::new(
                                "FormatConvertOpenAfter",
                                open_after,
                                "转换完成后自动打开输出位置",
                            )
                            .disabled(is_converting)
                            .on_change(cx.listener(
                                |this, next: &bool, _, cx| {
                                    this.set_open_after(*next, cx);
                                },
                            )),
                        )
                        .child(
                            div()
                                .flex()
                                .flex_row()
                                .items_center()
                                .gap(px(space::SM))
                                .child(
                                    Button::new("FormatConvertClearQueue", "清空队列")
                                        .danger()
                                        .icon(Icon::Trash)
                                        .disabled(!has_items || is_converting)
                                        .on_click(cx.listener(|this, _, window, cx| {
                                            this.clear_queue(window, cx);
                                        })),
                                )
                                .when(is_converting, |d| {
                                    d.child(
                                        Button::new("FormatConvertCancelAll", "全部取消")
                                            .secondary()
                                            .disabled(is_cancelling)
                                            .on_click(cx.listener(|this, _, _, cx| {
                                                this.cancel_all(cx);
                                            })),
                                    )
                                })
                                .child(
                                    Button::new("FormatConvertStart", start_label)
                                        .cta()
                                        .icon(if is_converting {
                                            Icon::Square
                                        } else {
                                            Icon::Play
                                        })
                                        .busy(is_scanning || is_cancelling)
                                        .disabled(!has_items && !is_converting)
                                        .on_click(cx.listener(|this, _, window, cx| {
                                            this.request_start(window, cx);
                                        })),
                                ),
                        ),
                ),
        );

        let history_rows: Vec<_> = self.history.iter().take(20).cloned().collect();
        let history_total = self.history.len();
        let history_rendered: Vec<_> = history_rows
            .iter()
            .enumerate()
            .map(|(i, e)| render_history_row(e, i, is_converting, cx))
            .collect();

        let history_card = div()
            .id("FormatConvertHistoryCard")
            .test_support()
            .accessibility_id("FormatConvertHistoryCard")
            .child(
                Card::new()
                    .child(
                        div()
                            .flex()
                            .flex_row()
                            .items_center()
                            .justify_between()
                            .pb(px(8.0))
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
                                            .child("最近转换历史"),
                                    )
                                    .child(Badge::new(
                                        format!("{history_total} 条"),
                                        BadgeTone::Neutral,
                                    )),
                            )
                            .child(
                                Button::new("FormatConvertClearHistory", "清空历史")
                                    .ghost()
                                    .disabled(history_total == 0)
                                    .on_click(cx.listener(|this, _, window, cx| {
                                        this.clear_history(window, cx);
                                    })),
                            ),
                    )
                    .when(history_rendered.is_empty(), |d| {
                        d.child(
                            div()
                                .py(px(16.0))
                                .text_size(px(font_size::CAPTION))
                                .text_color(tokens.text.tertiary)
                                .child("暂无转换记录，成功或失败的任务会自动保存在此处（最多保留 200 条）。"),
                        )
                    })
                    .when(!history_rendered.is_empty(), |d| {
                        d.child(div().flex().flex_col().children(history_rendered))
                    }),
            );

        div()
            .id("FormatConvertPage")
            .test_support()
            .accessibility_id("FormatConvertPage")
            .w_full()
            .child(
                PageScaffold::new("格式转换")
                    .subtitle("音视频 · 图片 · 加密音乐 · 原文件不动，同名自动加后缀")
                    .content_width(1360.0)
                    .badge(Badge::new(
                        if is_converting {
                            "转换中"
                        } else if has_items {
                            "已就绪"
                        } else {
                            "待导入"
                        },
                        if is_converting {
                            BadgeTone::Info
                        } else if has_items {
                            BadgeTone::Accent
                        } else {
                            BadgeTone::Neutral
                        },
                    ))
                    .insets(layout::FORMAT_CONVERT_INSETS)
                    .body(move |_| {
                        div()
                            .flex()
                            .flex_col()
                            .gap(px(space::MD))
                            .when_some(ffmpeg_notice, |d, n| d.child(n))
                            .when_some(status_notice, |d, n| d.child(n))
                            .child(drop_zone)
                            .child(filter_and_preset_bar)
                            .child(queue_list)
                            .child(bottom_bar)
                            .child(history_card)
                    }),
            )
    }
}
