//! 媒体解析页视图（严格沿用 WinUI `AutomationId` 作为控件 id）。

use crate::app_state::AppState;
use crate::pages::asset_parser::page::{
    AssetParserPage, ParserFilter, ParserMediaGroup, adaptive_media_height, group_download_key,
    media_download_key,
};
use crate::pages::{NavParam, PageId};
use gpui_kit::{
    AnyElement, Context, FontWeight, InteractiveElement, IntoElement, ParentElement as _, Render,
    StatefulInteractiveElement, Styled as _, StyledImage as _, TestSupportExt as _, Window, div,
    prelude::FluentBuilder as _, px,
};
use mt_contract::parser::ParserMediaItem;
use mt_ui::{
    ActiveTokens as _, Badge, BadgeTone, Button, Card, Checkbox, EmptyState, Icon, IconButton,
    InlineNotice, MediaGrid, MediaGridCard, NoticeSeverity, PageScaffold, PathField, ProgressLine,
    TextField, font_size, layout, radius, space,
};

fn history_thumb_key(entry_id: &str) -> String {
    format!("history|{entry_id}")
}

fn media_type_label(media_type: &str) -> &'static str {
    match media_type {
        "视频" => "视频",
        "图片" => "图片",
        "音频" => "音频",
        _ => "素材",
    }
}

fn media_type_icon(media_type: &str) -> Icon {
    match media_type {
        "视频" => Icon::Video,
        "图片" => Icon::Image,
        "音频" => Icon::Music,
        _ => Icon::AssetParser,
    }
}

fn media_type_badge_tone(media_type: &str) -> BadgeTone {
    match media_type {
        "视频" => BadgeTone::Accent,
        "图片" => BadgeTone::Info,
        "音频" => BadgeTone::Success,
        _ => BadgeTone::Neutral,
    }
}

fn quality_display(item: &ParserMediaItem) -> String {
    let quality = item.quality.trim();
    if !quality.is_empty() {
        return quality.to_string();
    }
    if !item.bitrate.trim().is_empty() {
        return format!("{} kbps", item.bitrate.trim());
    }
    if !item.format.trim().is_empty() {
        return item.format.trim().to_string();
    }
    "默认清晰度".to_string()
}

fn variant_meta(item: &ParserMediaItem) -> String {
    let mut parts: Vec<String> = Vec::new();
    let quality = item.quality.trim();
    if !quality.is_empty() {
        parts.push(quality.to_string());
    }
    if !item.bitrate.trim().is_empty() {
        parts.push(format!("{} kbps", item.bitrate.trim()));
    }
    if !item.format.trim().is_empty() {
        parts.push(item.format.trim().to_uppercase());
    }
    if !item.size.trim().is_empty() {
        parts.push(item.size.trim().to_string());
    }
    if parts.is_empty() {
        media_type_label(item.media_type.trim()).to_string()
    } else {
        parts.join(" · ")
    }
}

fn display_created_at(raw: &str) -> String {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        "未知时间".to_string()
    } else {
        trimmed.to_string()
    }
}

impl Render for AssetParserPage {
    fn render(&mut self, window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let tokens = *cx.tokens();

        // 渲染前为结果与历史缩略图发起后台拉取（已缓存则跳过）。
        let mut needed: Vec<(String, String, String)> = Vec::new();
        let current_link = self
            .current_entry
            .as_ref()
            .map(|e| e.link.clone())
            .unwrap_or_default();
        for item in &self.results {
            let url = item.thumbnail_url.trim();
            if url.is_empty() {
                continue;
            }
            let key = url.to_string();
            if !self.thumbnails.contains_key(&key) && !self.requested_thumbnails.contains(&key) {
                needed.push((key, url.to_string(), current_link.clone()));
            }
        }
        for entry in &self.history {
            let key = history_thumb_key(&entry.id);
            if self.thumbnails.contains_key(&key) || self.requested_thumbnails.contains(&key) {
                continue;
            }
            if let Some(item) = entry
                .items
                .iter()
                .find(|i| !i.thumbnail_url.trim().is_empty())
            {
                needed.push((
                    key,
                    item.thumbnail_url.trim().to_string(),
                    entry.link.clone(),
                ));
            }
        }
        for (key, url, link) in needed {
            self.ensure_thumbnail(&key, &url, &link, window, cx);
        }

        let narrow = f32::from(window.viewport_size().width) < 960.0;

        // ---------------- 输入与解析配置卡 ----------------
        let segment_slot = |active: bool, btn: Button| {
            div()
                .flex()
                .items_center()
                .rounded(px(radius::CONTROL))
                .when(active, |d| {
                    d.bg(tokens.accent.subtle)
                        .border_1()
                        .border_color(tokens.accent.border)
                })
                .child(btn)
        };
        let source_group = div()
            .flex()
            .flex_row()
            .items_center()
            .gap(px(2.0))
            .p(px(2.0))
            .rounded(px(radius::CONTROL))
            .bg(tokens.surface.recessed)
            .border_1()
            .border_color(tokens.border.normal)
            .child(segment_slot(
                self.parse_source == "parse-video",
                Button::new("ParserSourceParseVideo", "parse-video")
                    .compact()
                    .on_click(
                        cx.listener(|this, _, _, cx| this.set_parse_source("parse-video", cx)),
                    ),
            ))
            .child(segment_slot(
                self.parse_source == "flyparse",
                Button::new("ParserSourceFlyparse", "flyparse")
                    .compact()
                    .on_click(cx.listener(|this, _, _, cx| this.set_parse_source("flyparse", cx))),
            ));
        let mode_group = div()
            .flex()
            .flex_row()
            .items_center()
            .gap(px(2.0))
            .p(px(2.0))
            .rounded(px(radius::CONTROL))
            .bg(tokens.surface.recessed)
            .border_1()
            .border_color(tokens.border.normal)
            .child(segment_slot(
                self.download_mode == "manual",
                Button::new("ParserModeManual", "先预览")
                    .compact()
                    .on_click(cx.listener(|this, _, _, cx| this.set_download_mode("manual", cx))),
            ))
            .child(segment_slot(
                self.download_mode == "automatic",
                Button::new("ParserModeAuto", "自动最高画质")
                    .compact()
                    .on_click(
                        cx.listener(|this, _, _, cx| this.set_download_mode("automatic", cx)),
                    ),
            ));

        let auto_targets_bar = self.is_auto_mode().then(|| {
            div()
                .id("ParserAutoTargetsBar")
                .test_support()
                .accessibility_id("ParserAutoTargetsBar")
                .flex()
                .flex_row()
                .flex_wrap()
                .items_center()
                .gap(px(12.0))
                .child(
                    Checkbox::new("ParserAutoAudio", self.auto_audio, "音频").on_change(
                        cx.listener(|this, next: &bool, _, cx| this.set_auto_audio(*next, cx)),
                    ),
                )
                .child(
                    Checkbox::new("ParserAutoVideo", self.auto_video, "视频").on_change(
                        cx.listener(|this, next: &bool, _, cx| this.set_auto_video(*next, cx)),
                    ),
                )
                .child(
                    Checkbox::new("ParserAutoImage", self.auto_image, "图片").on_change(
                        cx.listener(|this, next: &bool, _, cx| this.set_auto_image(*next, cx)),
                    ),
                )
                .child(
                    Checkbox::new("ParserAutoText", self.auto_text, "文案").on_change(
                        cx.listener(|this, next: &bool, _, cx| this.set_auto_text(*next, cx)),
                    ),
                )
        });

        let parse_disabled = self.is_parsing;
        let stop_disabled = !self.is_parsing;

        let input_card = div()
            .id("AssetParserInputCard")
            .test_support()
            .accessibility_id("AssetParserInputCard")
            .child(
                Card::new().padding(space::MD).child(
                    div()
                        .flex()
                        .flex_col()
                        .gap(px(10.0))
                        .child(
                            div()
                                .flex()
                                .flex_row()
                                .items_center()
                                .gap(px(space::SM))
                                .child(
                                    div().flex_1().min_w_0().child(
                                        TextField::new("AssetParserLinksInput", &self.links_input)
                                            .prefix(Icon::Clipboard),
                                    ),
                                )
                                .child(
                                    Button::new("AssetParserPaste", "粘贴")
                                        .compact()
                                        .icon(Icon::Clipboard)
                                        .disabled(parse_disabled)
                                        .on_click(cx.listener(|this, _, window, cx| {
                                            this.paste_from_clipboard(window, cx);
                                        })),
                                )
                                .child(
                                    Button::new("AssetParserParse", "解析链接")
                                        .primary()
                                        .disabled(parse_disabled)
                                        .busy(parse_disabled)
                                        .on_click(cx.listener(|this, _, window, cx| {
                                            this.start_parse(window, cx);
                                        })),
                                )
                                .child(
                                    Button::new("AssetParserStopParse", "停止")
                                        .compact()
                                        .disabled(stop_disabled)
                                        .on_click(cx.listener(|this, _, _, cx| {
                                            this.stop_parse(cx);
                                        })),
                                )
                                .child(Button::new("AssetParserClear", "清空").compact().on_click(
                                    cx.listener(|this, _, window, cx| {
                                        this.clear_input(window, cx);
                                    }),
                                )),
                        )
                        .child(
                            div()
                                .flex()
                                .flex_row()
                                .flex_wrap()
                                .items_center()
                                .gap(px(10.0))
                                .child(
                                    div()
                                        .text_size(px(font_size::LABEL))
                                        .text_color(tokens.text.secondary)
                                        .child("解析源"),
                                )
                                .child(source_group)
                                .child(
                                    div()
                                        .text_size(px(font_size::LABEL))
                                        .text_color(tokens.text.secondary)
                                        .child("下载模式"),
                                )
                                .child(mode_group),
                        )
                        .when_some(auto_targets_bar, |d, bar| d.child(bar))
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
                                        .text_color(tokens.text.secondary)
                                        .child("保存到"),
                                )
                                .child(
                                    div().flex_1().min_w(px(240.0)).child(
                                        PathField::new(
                                            "AssetParserDownloadDirectory",
                                            self.download_directory.clone(),
                                        )
                                        .placeholder("下载目录")
                                        .tooltip(self.download_directory.clone())
                                        .on_choose(
                                            "AssetParserChooseDirectory",
                                            "更改",
                                            cx.listener(|this, _, window, cx| {
                                                this.choose_download_directory(window, cx);
                                            }),
                                        ),
                                    ),
                                )
                                .child(
                                    Checkbox::new(
                                        "AssetParserOpenFolderAfterDownload",
                                        self.open_folder_after_download,
                                        "下载完成后打开",
                                    )
                                    .on_change(cx.listener(
                                        |this, next: &bool, _, cx| {
                                            this.set_open_folder_after_download(*next, cx);
                                        },
                                    )),
                                ),
                        )
                        .child(
                            div()
                                .id("ParserSupportedPlatforms")
                                .test_support()
                                .accessibility_id("ParserSupportedPlatforms")
                                .text_size(px(font_size::CAPTION))
                                .text_color(tokens.text.tertiary)
                                .child(self.supported_platforms_text()),
                        ),
                ),
            );

        // ---------------- 反馈与账号提示条 ----------------
        let error_bar = self.error_banner.as_ref().map(|(sev, title, msg)| {
            div()
                .id("AssetParserErrorBar")
                .test_support()
                .accessibility_id("AssetParserErrorBar")
                .child(InlineNotice::new(*sev, title.clone(), msg.clone()))
        });
        let account_bar = (self.is_flyparse() && !self.has_saved_account).then(|| {
            div()
                .id("AssetParserAccountBar")
                .test_support()
                .accessibility_id("AssetParserAccountBar")
                .child(
                    InlineNotice::new(
                        NoticeSeverity::Warning,
                        "尚未登录飞解析账号",
                        "当前解析源为 flyparse，需填写自己的账号；本页不会自动切换到 parse-video。",
                    )
                    .action(
                        Button::new("AssetParserAccountManage", "账号管理")
                            .compact()
                            .on_click(cx.listener(|this, _, window, cx| {
                                this.open_account_dialog(window, cx);
                            })),
                    ),
                )
        });
        let account_feedback = self.account_banner.as_ref().map(|(sev, title, msg)| {
            div()
                .id("AssetParserAccountNotice")
                .test_support()
                .accessibility_id("AssetParserAccountNotice")
                .child(InlineNotice::new(*sev, title.clone(), msg.clone()))
        });

        // ---------------- 结果面板 ----------------
        let all_groups = self.build_groups();
        let (count_all, count_images, count_videos, count_audio) = {
            let all = all_groups.len();
            let images = all_groups.iter().filter(|g| g.media_type == "图片").count();
            let videos = all_groups.iter().filter(|g| g.media_type == "视频").count();
            let audio = all_groups.iter().filter(|g| g.media_type == "音频").count();
            (all, images, videos, audio)
        };
        let visible_groups = self.visible_groups();
        let selected_count = self.selected_count();
        let has_results = !self.results.is_empty();
        let title_text = if self.result_title.trim().is_empty() {
            "解析结果".to_string()
        } else {
            self.result_title.clone()
        };
        let summary_text = self.result_summary.clone();

        let filter_btn = |id: &'static str,
                          label: String,
                          target: ParserFilter,
                          active: bool,
                          cx: &mut Context<Self>| {
            let btn = Button::new(id, label)
                .compact()
                .on_click(cx.listener(move |this, _, _, cx| this.set_filter(target, cx)));
            if active { btn.primary() } else { btn }
        };

        let results_header = div()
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
                        div()
                            .text_size(px(font_size::CARD_TITLE))
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(tokens.text.primary)
                            .child(title_text),
                    )
                    .when(self.result_used_image_fallback, |d| {
                        d.child(Badge::new("已改用图片结果", BadgeTone::Warning))
                    })
                    .when(!summary_text.trim().is_empty(), |d| {
                        d.child(
                            div()
                                .text_size(px(font_size::CAPTION))
                                .text_color(tokens.text.secondary)
                                .child(summary_text),
                        )
                    }),
            )
            .child(
                div()
                    .flex()
                    .flex_row()
                    .items_center()
                    .gap(px(space::SM))
                    .child(
                        Button::new("AssetParserNewParse", "新解析")
                            .compact()
                            .on_click(cx.listener(|this, _, window, cx| {
                                this.new_parse(window, cx);
                            })),
                    )
                    .child(
                        Button::new(
                            "AssetParserDownloadSelected",
                            format!("下载已选 ({selected_count})"),
                        )
                        .primary()
                        .disabled(selected_count == 0 || !has_results)
                        .on_click(cx.listener(|this, _, window, cx| {
                            this.download_selected(window, cx);
                        })),
                    ),
            );

        let filter_bar = div()
            .flex()
            .flex_row()
            .flex_wrap()
            .items_center()
            .gap(px(space::SM))
            .child(filter_btn(
                "ParserFilterAll",
                format!("全部 {count_all}"),
                ParserFilter::All,
                self.active_filter == ParserFilter::All,
                cx,
            ))
            .child(filter_btn(
                "ParserFilterImages",
                format!("图片 {count_images}"),
                ParserFilter::Images,
                self.active_filter == ParserFilter::Images,
                cx,
            ))
            .child(filter_btn(
                "ParserFilterVideos",
                format!("视频 {count_videos}"),
                ParserFilter::Videos,
                self.active_filter == ParserFilter::Videos,
                cx,
            ))
            .child(filter_btn(
                "ParserFilterAudio",
                format!("音频 {count_audio}"),
                ParserFilter::Audio,
                self.active_filter == ParserFilter::Audio,
                cx,
            ));

        let quick_select_bar =
            div()
                .flex()
                .flex_row()
                .flex_wrap()
                .items_center()
                .justify_between()
                .gap(px(space::SM))
                .child(
                    div()
                        .text_size(px(font_size::CAPTION))
                        .text_color(tokens.text.secondary)
                        .child(format!("已选 {selected_count} 项")),
                )
                .child(
                    div()
                        .flex()
                        .flex_row()
                        .flex_wrap()
                        .items_center()
                        .gap(px(6.0))
                        .child(Button::new("ParserSelectAll", "全选").compact().on_click(
                            cx.listener(|this, _, _, cx| {
                                this.select_all_groups(cx);
                            }),
                        ))
                        .child(
                            Button::new("ParserClearSelection", "清空选择")
                                .compact()
                                .on_click(cx.listener(|this, _, _, cx| {
                                    this.clear_selection(cx);
                                })),
                        )
                        .child(
                            Button::new("ParserSelectVideos", "只选视频")
                                .compact()
                                .on_click(cx.listener(|this, _, _, cx| {
                                    this.select_groups_by_type("视频", cx);
                                })),
                        )
                        .child(
                            Button::new("ParserSelectImages", "只选图片")
                                .compact()
                                .on_click(cx.listener(|this, _, _, cx| {
                                    this.select_groups_by_type("图片", cx);
                                })),
                        ),
                );

        let caption_panel = (!self.result_text.trim().is_empty()).then(|| {
            div()
                .flex()
                .flex_col()
                .gap(px(6.0))
                .p(px(10.0))
                .rounded(px(radius::CONTROL))
                .bg(tokens.surface.inset)
                .child(
                    div()
                        .flex()
                        .flex_row()
                        .items_center()
                        .justify_between()
                        .gap(px(space::SM))
                        .child(
                            div()
                                .text_size(px(font_size::LABEL))
                                .text_color(tokens.text.secondary)
                                .child("文案"),
                        )
                        .child(
                            Button::new("AssetParserCopyText", "复制文案")
                                .compact()
                                .icon(Icon::Copy)
                                .on_click(cx.listener(|this, _, _, cx| {
                                    this.copy_result_text(cx);
                                })),
                        ),
                )
                .child(
                    div()
                        .text_size(px(font_size::CAPTION))
                        .text_color(tokens.text.primary)
                        .child(self.result_text.clone()),
                )
        });

        let extra_info_panel = (!self.result_additional_info.trim().is_empty()).then(|| {
            div()
                .text_size(px(font_size::CAPTION))
                .text_color(tokens.text.tertiary)
                .child(self.result_additional_info.clone())
        });

        let empty_hint = if has_results {
            "当前筛选下没有可展示的素材。"
        } else {
            "粘贴链接或分享文本后解析"
        };
        let empty_subtitle = if has_results {
            "可以切换类型筛选，或点击「新解析」重新开始。"
        } else {
            "支持多行链接，默认按当前选择的解析源执行，不会自动切换。"
        };

        let results_content = if visible_groups.is_empty() {
            div()
                .id("AssetParserResults")
                .test_support()
                .accessibility_id("AssetParserResults")
                .child(EmptyState::new(
                    Icon::AssetParser,
                    empty_hint,
                    empty_subtitle,
                ))
                .into_any_element()
        } else {
            let cards: Vec<AnyElement> = visible_groups
                .iter()
                .map(|group| {
                    render_media_card(
                        group,
                        self.variant_index(group),
                        self.selected_group_keys.contains(&group.key),
                        &self.thumbnails,
                        &self.thumbnail_sizes,
                        &self.downloads,
                        cx,
                    )
                })
                .collect();
            div()
                .child(
                    MediaGrid::new("AssetParserResults")
                        .gap(10.0)
                        .children(cards),
                )
                .into_any_element()
        };

        let results_panel = Card::new().padding(16.0).child(
            div()
                .flex()
                .flex_col()
                .gap(px(10.0))
                .child(results_header)
                .child(filter_bar)
                .child(quick_select_bar)
                .when_some(caption_panel, |d, p| d.child(p))
                .when_some(extra_info_panel, |d, p| d.child(p))
                .child(results_content),
        );

        // ---------------- 历史记录栏 ----------------
        let history_count_text = if self.history.is_empty() {
            String::new()
        } else {
            format!("{} 条", self.history.len())
        };
        let history_rows: Vec<AnyElement> = self
            .history
            .iter()
            .map(|entry| {
                let entry_id = entry.id.clone();
                let title = if entry.title.trim().is_empty() {
                    entry.link.clone()
                } else {
                    entry.title.clone()
                };
                let meta = format!(
                    "{} · {} · {} 项",
                    if entry.source.trim().is_empty() {
                        "parse-video"
                    } else {
                        entry.source.trim()
                    },
                    display_created_at(&entry.created_at),
                    entry.items.len()
                );
                let thumb = self.thumbnails.get(&history_thumb_key(&entry.id)).cloned();
                let thumb_el = if let Some(image) = thumb {
                    div()
                        .w(px(84.0))
                        .h(px(72.0))
                        .rounded(px(radius::CONTROL))
                        .overflow_hidden()
                        .child(
                            gpui_kit::img(image)
                                .w_full()
                                .h_full()
                                .object_fit(gpui_kit::ObjectFit::Cover),
                        )
                        .into_any_element()
                } else {
                    div()
                        .w(px(84.0))
                        .h(px(72.0))
                        .rounded(px(radius::CONTROL))
                        .bg(tokens.surface.inset)
                        .flex()
                        .items_center()
                        .justify_center()
                        .child(Icon::History.element(18.0).text_color(tokens.text.tertiary))
                        .into_any_element()
                };
                let id_reparse = entry_id.clone();
                let id_redownload = entry_id.clone();
                let id_delete = entry_id.clone();
                div()
                    .id(format!("ParserHistoryRow-{}", entry_id))
                    .test_support()
                    .accessibility_id("ParserHistoryRow")
                    .flex()
                    .flex_col()
                    .gap(px(6.0))
                    .p(px(8.0))
                    .rounded(px(radius::CONTROL))
                    .bg(tokens.surface.inset)
                    .child(
                        div().flex().flex_row().gap(px(8.0)).child(thumb_el).child(
                            div()
                                .flex()
                                .flex_col()
                                .gap(px(4.0))
                                .min_w_0()
                                .flex_1()
                                .child(
                                    div()
                                        .text_size(px(font_size::COMPACT))
                                        .font_weight(FontWeight::SEMIBOLD)
                                        .text_color(tokens.text.primary)
                                        .child(title),
                                )
                                .child(
                                    div()
                                        .text_size(px(font_size::META_SMALL))
                                        .text_color(tokens.text.tertiary)
                                        .child(meta),
                                ),
                        ),
                    )
                    .child(
                        div()
                            .flex()
                            .flex_row()
                            .flex_wrap()
                            .items_center()
                            .gap(px(6.0))
                            .child(
                                Button::new("ParserInlineHistoryReparse", "重新解析")
                                    .compact()
                                    .on_click(cx.listener(move |this, _, window, cx| {
                                        this.reparse_history(&id_reparse, window, cx);
                                    })),
                            )
                            .child(
                                Button::new("ParserInlineHistoryRedownload", "重新下载")
                                    .compact()
                                    .on_click(cx.listener(move |this, _, window, cx| {
                                        this.redownload_history(&id_redownload, window, cx);
                                    })),
                            )
                            .child(
                                Button::new("ParserInlineHistoryDelete", "删除")
                                    .compact()
                                    .danger()
                                    .on_click(cx.listener(move |this, _, _, cx| {
                                        this.delete_history(&id_delete, cx);
                                    })),
                            ),
                    )
                    .into_any_element()
            })
            .collect();

        let history_body: AnyElement = if history_rows.is_empty() {
            div()
                .text_size(px(font_size::CAPTION))
                .text_color(tokens.text.tertiary)
                .py(px(12.0))
                .child("还没有解析记录")
                .into_any_element()
        } else {
            div()
                .id("AssetParserInlineHistoryList")
                .test_support()
                .accessibility_id("AssetParserInlineHistoryList")
                .flex()
                .flex_col()
                .gap(px(8.0))
                .children(history_rows)
                .into_any_element()
        };

        let history_card = div()
            .id("AssetParserInlineHistoryCard")
            .test_support()
            .accessibility_id("AssetParserInlineHistoryCard")
            .when(narrow, |d| d.w_full())
            .when(!narrow, |d| d.w(px(344.0)))
            .child(
                Card::new().padding(space::MD).child(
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
                                        .flex()
                                        .flex_row()
                                        .items_center()
                                        .gap(px(6.0))
                                        .child(
                                            div()
                                                .text_size(px(font_size::CARD_TITLE))
                                                .font_weight(FontWeight::SEMIBOLD)
                                                .text_color(tokens.text.primary)
                                                .child("解析历史"),
                                        )
                                        .when(!history_count_text.is_empty(), |d| {
                                            d.child(
                                                div()
                                                    .text_size(px(font_size::CAPTION))
                                                    .text_color(tokens.text.tertiary)
                                                    .child(history_count_text),
                                            )
                                        }),
                                )
                                .child(
                                    IconButton::new(
                                        "AssetParserInlineRefreshHistory",
                                        Icon::RefreshCw,
                                        "刷新历史",
                                    )
                                    .ghost()
                                    .on_click(cx.listener(
                                        |this, _, _, cx| {
                                            this.refresh_history(cx);
                                        },
                                    )),
                                ),
                        )
                        .child(
                            div()
                                .id("AssetParserInlineHistoryScroll")
                                .test_support()
                                .accessibility_id("AssetParserInlineHistoryScroll")
                                .max_h(px(520.0))
                                .overflow_y_scroll()
                                .child(history_body),
                        ),
                ),
            );

        let workspace_body = if narrow {
            div()
                .flex()
                .flex_col()
                .gap(px(12.0))
                .child(results_panel)
                .child(history_card)
        } else {
            div()
                .flex()
                .flex_row()
                .items_start()
                .gap(px(12.0))
                .child(div().flex_1().min_w_0().child(results_panel))
                .child(history_card)
        };

        let body_element = div()
            .flex()
            .flex_col()
            .gap(px(12.0))
            .child(input_card)
            .when_some(account_bar, |d, b| d.child(b))
            .when_some(account_feedback, |d, b| d.child(b))
            .when_some(error_bar, |d, b| d.child(b))
            .child(workspace_body);

        let open_settings = Button::new("AssetParserOpenSettings", "去设置配工具")
            .compact()
            .icon(Icon::Settings)
            .on_click(|_, window, cx| {
                AppState::navigate(
                    PageId::Settings,
                    Some(NavParam::Section("tools".into())),
                    window,
                    cx,
                );
            });
        let manage_account = Button::new("AssetParserManageAccount", "账号管理")
            .compact()
            .icon(Icon::User)
            .on_click(cx.listener(|this, _, window, cx| {
                this.open_account_dialog(window, cx);
            }));

        let modal = self.account_modal.clone();

        div()
            .id("AssetParserPage")
            .track_focus(&self.focus_handle)
            .test_support()
            .accessibility_id("AssetParserPage")
            .relative()
            .w_full()
            .min_h_full()
            .child(
                PageScaffold::new("媒体解析")
                    .subtitle("粘贴分享链接，按选定解析源提取素材与文案：parse-video 本地免账号，flyparse 使用自己的账号。")
                    .badge(Badge::new(
                        if self.is_parsing { "解析中" } else { "双解析源" },
                        if self.is_parsing {
                            BadgeTone::Accent
                        } else {
                            BadgeTone::Neutral
                        },
                    ))
                    .insets(layout::ASSET_PARSER_INSETS)
                    .content_width(1280.0)
                    .actions(vec![open_settings.into_any_element(), manage_account.into_any_element()])
                    .body(move |_| body_element),
            )
            .child(modal)
    }
}

#[allow(clippy::too_many_arguments)]
fn render_media_card(
    group: &ParserMediaGroup,
    variant_index: usize,
    selected: bool,
    thumbnails: &std::collections::HashMap<String, std::sync::Arc<gpui_kit::RenderImage>>,
    thumbnail_sizes: &std::collections::HashMap<String, (u32, u32)>,
    downloads: &std::collections::HashMap<String, crate::pages::asset_parser::page::DownloadState>,
    cx: &mut Context<AssetParserPage>,
) -> AnyElement {
    let tokens = *cx.tokens();
    let variant = match group.variants.get(variant_index) {
        Some(v) => v.clone(),
        None => group.variants.first().cloned().unwrap_or_default(),
    };
    let thumb_key = variant.thumbnail_url.trim().to_string();
    let thumbnail = if thumb_key.is_empty() {
        None
    } else {
        thumbnails.get(&thumb_key).cloned()
    };
    let size = thumbnail_sizes.get(&thumb_key).copied();
    let media_height = adaptive_media_height(size, 220.0);
    let media_type = group.media_type.clone();
    let placeholder = div()
        .w_full()
        .h_full()
        .flex()
        .flex_col()
        .items_center()
        .justify_center()
        .gap(px(6.0))
        .child(
            media_type_icon(&media_type)
                .element(26.0)
                .text_color(tokens.text.tertiary),
        )
        .child(
            div()
                .text_size(px(font_size::CAPTION))
                .text_color(tokens.text.tertiary)
                .child("暂无缩略图"),
        );

    let top_left = Badge::new(
        media_type_label(&media_type),
        media_type_badge_tone(&media_type),
    )
    .into_any_element();

    let group_key_for_toggle = group.key.clone();
    let top_right = Checkbox::new("ParserMediaSelect", selected, "").on_change(cx.listener(
        move |this, next: &bool, _, cx| {
            this.set_group_selected(&group_key_for_toggle, *next, cx);
        },
    ));

    let dkey =
        group_download_key(group, variant_index).unwrap_or_else(|| media_download_key(&variant));
    let dstate = downloads.get(&dkey).cloned();
    let is_active = dstate.as_ref().is_some_and(|s| s.is_active);

    let quality_btn = (group.variants.len() > 1).then(|| {
        let gk = group.key.clone();
        let label = format!("清晰度：{}", quality_display(&variant));
        Button::new("ParserMediaQuality", label)
            .compact()
            .on_click(cx.listener(move |this, _, _, cx| {
                this.cycle_quality(&gk, cx);
            }))
            .into_any_element()
    });

    let url_copy = variant.url.clone();
    let item_download = variant.clone();
    let dkey_cancel = dkey.clone();
    let download_label = match dstate.as_ref() {
        Some(state) if state.is_active => "下载中",
        Some(state) if state.is_done => "重新下载",
        Some(state) if state.error.is_some() => "重试",
        Some(state) if state.is_cancelled => "重新下载",
        _ => "下载",
    }
    .to_string();
    let download_btn = Button::new("ParserMediaDownload", download_label)
        .compact()
        .primary()
        .disabled(is_active || variant.url.trim().is_empty())
        .on_click(cx.listener(move |this, _, window, cx| {
            this.start_download(&item_download, window, cx);
        }));
    let cancel_btn = is_active.then(|| {
        Button::new("ParserMediaCancel", "取消")
            .compact()
            .danger()
            .on_click(cx.listener(move |this, _, _, cx| {
                this.cancel_download(&dkey_cancel, cx);
            }))
            .into_any_element()
    });

    let progress = dstate.as_ref().map(|state| {
        let id = format!("ParserMediaProgress-{}", group.key);
        let status_line = div()
            .text_size(px(font_size::META_SMALL))
            .text_color(if state.error.is_some() {
                tokens.status.error
            } else {
                tokens.text.secondary
            })
            .child(match state.error.as_ref() {
                Some(err) => format!("{}：{err}", state.status),
                None => state.status.clone(),
            });
        div()
            .flex()
            .flex_col()
            .gap(px(4.0))
            .when(state.is_active || state.is_done, |d| {
                d.child(ProgressLine::new(id, state.progress))
            })
            .child(status_line)
    });
    let footer = div()
        .flex()
        .flex_col()
        .gap(px(6.0))
        .when_some(quality_btn, |d, b| d.child(b))
        .child(
            div()
                .flex()
                .flex_row()
                .flex_wrap()
                .items_center()
                .gap(px(6.0))
                .child(
                    Button::new("ParserMediaCopyLink", "复制链接")
                        .compact()
                        .icon(Icon::Copy)
                        .on_click(cx.listener(move |this, _, _, cx| {
                            this.copy_media_link(&url_copy, cx);
                        })),
                )
                .child(download_btn)
                .when_some(cancel_btn, |d, b| d.child(b)),
        )
        .when_some(progress, |d, p| d.child(p));

    MediaGridCard::new(
        format!("ParserMediaCard-{}", group.key),
        group.display_name.clone(),
    )
    .width(220.0)
    .media_height(media_height)
    .selected(selected)
    .thumbnail(thumbnail)
    .placeholder(placeholder)
    .top_left_badge(top_left)
    .top_right_badge(top_right)
    .subtitle(variant_meta(&variant))
    .footer(footer)
    .into_any_element()
}
