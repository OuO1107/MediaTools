use crate::pages::PageId;
use crate::pages::ingest::page::{IngestPage, IngestRowFilter};
use gpui_kit::base::animation::cubic_bezier;
use gpui_kit::{
    Animation, AnimationExt, Context, ElementId, ExternalPaths, FontWeight, InteractiveElement,
    IntoElement, ParentElement as _, Render, StatefulInteractiveElement, Styled as _, Window, div,
    prelude::FluentBuilder as _, px,
};
use mt_services::DiskSpaceLevel;
use mt_ui::{
    ActiveTokens as _, Badge, BadgeTone, Button, Card, Checkbox, Disclosure, EmptyState, Icon,
    InlineNotice, NoticeSeverity, PageScaffold, PathField, ProgressLine, ScrollableElement as _,
    Segmented, Switch, TextField, WidthClass, font_size, fonts, radius, space,
};
use std::time::Duration;

impl Render for IngestPage {
    fn render(&mut self, _window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let tokens = *cx.tokens();
        let busy = self.is_copying || self.is_verifying;

        let header_actions = div()
            .flex()
            .flex_row()
            .flex_wrap()
            .items_center()
            .gap(px(space::SM))
            .child(
                Button::new("IngestLoadManifestButton", "恢复上次清单")
                    .secondary()
                    .icon(Icon::History)
                    .disabled(busy)
                    .on_click(cx.listener(|this, _, _, cx| this.load_latest_manifest(cx))),
            )
            .child(
                Button::new("IngestRefreshButton", "刷新存储卡")
                    .secondary()
                    .icon(Icon::RefreshCw)
                    .disabled(busy)
                    .on_click(cx.listener(|this, _, _, cx| this.refresh_drives(cx))),
            );

        // 存储卡选择列表
        let mut drive_list = div()
            .id("IngestDriveSelector")
            .flex()
            .flex_col()
            .gap(px(space::SM));

        if self.drives.is_empty() {
            drive_list = drive_list.child(div().w_full().child(EmptyState::new(
                Icon::HardDrive,
                "未检测到可移动存储卡",
                "请插入 SD / CFexpress 读卡器后点刷新，或手动选择源目录进行只读安全拷卡",
            )));
        } else {
            for (idx, d) in self.drives.iter().enumerate() {
                let selected = self.selected_source_root.eq_ignore_ascii_case(&d.root);
                let root = d.root.clone();
                let used = d.used_bytes();
                let title = if d.label.is_empty() {
                    format!("存储卡 ({})", d.root)
                } else {
                    format!("{} ({})", d.label, d.root)
                };
                let subtitle = format!(
                    "已用 {} / 总计 {}",
                    Self::format_bytes(d.used_bytes()),
                    Self::format_bytes(d.total_bytes)
                );
                drive_list = drive_list.child(
                    div()
                        .id(("ingest-drive", idx))
                        .w_full()
                        .p(px(12.0))
                        .rounded(px(radius::CONTROL))
                        .bg(if selected {
                            tokens.accent.subtle
                        } else {
                            tokens.surface.inset
                        })
                        .border_1()
                        .border_color(if selected {
                            tokens.accent.base
                        } else {
                            tokens.border.normal
                        })
                        .cursor_pointer()
                        .on_click(cx.listener(move |this, _, _, cx| {
                            this.select_drive(root.clone(), used, cx);
                        }))
                        .flex()
                        .flex_col()
                        .gap(px(4.0))
                        .child(
                            div()
                                .flex()
                                .flex_row()
                                .items_center()
                                .justify_between()
                                .gap(px(6.0))
                                .child(
                                    div()
                                        .font_weight(FontWeight::SEMIBOLD)
                                        .text_size(px(font_size::BODY))
                                        .child(title),
                                )
                                .when(selected, |el| {
                                    el.child(Badge::new("已选", BadgeTone::Accent))
                                }),
                        )
                        .child(
                            div()
                                .text_size(px(font_size::CAPTION))
                                .text_color(tokens.text.tertiary)
                                .child(subtitle),
                        ),
                );
            }
        }

        let source_section = div()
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
                            .text_size(px(font_size::LABEL))
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(tokens.text.secondary)
                            .child("来源存储卡"),
                    )
                    .child(
                        Button::new("IngestPickSourceButton", "手动选源目录")
                            .compact()
                            .icon(Icon::Folder)
                            .disabled(busy)
                            .on_click(cx.listener(|this, _, _, cx| this.pick_source_folder(cx))),
                    ),
            )
            .child(drive_list)
            .when(!self.selected_source_root.is_empty(), |d| {
                d.child(
                    div()
                        .text_size(px(font_size::CAPTION))
                        .text_color(tokens.text.secondary)
                        .child(format!("当前源路径：{}", self.selected_source_root)),
                )
            });

        // 目标目录与选项
        let space_banner = self.disk_space.as_ref().and_then(|st| match st.level {
            DiskSpaceLevel::Ok | DiskSpaceLevel::Unknown => None,
            DiskSpaceLevel::Warning => Some(InlineNotice::new(
                NoticeSeverity::Warning,
                "磁盘剩余空间偏紧",
                st.message.clone(),
            )),
            DiskSpaceLevel::Insufficient => Some(InlineNotice::new(
                NoticeSeverity::Error,
                "目标磁盘空间不足",
                st.message.clone(),
            )),
        });

        let destination_section = div()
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
                            .text_size(px(font_size::LABEL))
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(tokens.text.secondary)
                            .child("拷入目的地"),
                    )
                    .when(self.custom_destination.is_some(), |d| {
                        d.child(
                            Button::new("IngestResetDestinationButton", "恢复自动模板")
                                .ghost()
                                .compact()
                                .icon(Icon::RotateCcw)
                                .disabled(busy)
                                .on_click(cx.listener(|this, _, _, cx| {
                                    this.reset_destination(cx);
                                })),
                        )
                    }),
            )
            .child(
                PathField::new("IngestDestinationField", self.resolved_destination.clone())
                    .disabled(busy)
                    .on_choose(
                        "IngestPickDestinationButton",
                        "更改目录",
                        cx.listener(|this, _, _, cx| this.pick_destination_folder(cx)),
                    ),
            )
            .child(
                div()
                    .w_full()
                    .child(TextField::new("IngestProjectSuffixBox", &self.suffix_input)),
            )
            .when_some(space_banner, |d, b| d.child(b));

        let switch_row = Switch::new(
            "IngestCopyAndSortToggle",
            self.copy_and_sort,
            "拷贝后按后缀整理",
        )
        .disabled(busy)
        .on_change(cx.listener(|this, v: &bool, _, cx| {
            this.copy_and_sort = *v;
            cx.notify();
        }));

        let more_options =
            Disclosure::new("IngestMoreOptions", "更多收卡选项", self.more_options_open)
                .on_toggle(cx.listener(|this, open: &bool, _, cx| {
                    this.more_options_open = *open;
                    cx.notify();
                }))
                .child(
                    div()
                        .flex()
                        .flex_col()
                        .gap(px(space::SM))
                        .child(
                            Checkbox::new(
                                "IngestCopyXmlBox",
                                self.copy_xml,
                                "同时复制相机 XML 伴随文件",
                            )
                            .disabled(busy)
                            .on_change(cx.listener(
                                |this, v: &bool, _, cx| {
                                    this.copy_xml = *v;
                                    cx.notify();
                                },
                            )),
                        )
                        .child(
                            Checkbox::new(
                                "IngestOpenAfterBox",
                                self.open_after_copy,
                                "收卡完成后打开目标文件夹",
                            )
                            .disabled(busy)
                            .on_change(cx.listener(
                                |this, v: &bool, _, cx| {
                                    this.open_after_copy = *v;
                                    cx.notify();
                                },
                            )),
                        ),
                );

        let bottom_actions = div()
            .flex()
            .flex_col()
            .gap(px(space::SM))
            .child(
                Button::new("IngestStartButton", "开始收卡")
                    .cta()
                    .full_width()
                    .icon(Icon::Ingest)
                    .busy(self.is_copying)
                    .disabled(busy || self.selected_source_root.is_empty())
                    .on_click(cx.listener(|this, _, window, cx| {
                        this.start_ingest(window, cx);
                    })),
            )
            .when(busy, |d| {
                d.child(
                    Button::new("IngestCancelButton", "取消")
                        .danger()
                        .full_width()
                        .on_click(cx.listener(|this, _, _, cx| {
                            this.cancel_active(cx);
                        })),
                )
            });

        // 左栏：来源 + 目的地 + 选项 + 底部通栏 CTA
        let left_card = Card::new().child(
            div()
                .flex()
                .flex_col()
                .gap(px(14.0))
                .child(source_section)
                .child(destination_section)
                .child(switch_row)
                .child(more_options)
                .child(bottom_actions),
        );

        // 右栏顶部四项大计数
        let copied_count = self
            .rows
            .iter()
            .filter(|r| matches!(r.state.as_str(), "Copied" | "Verified"))
            .count();
        let copied_size_text = Self::format_bytes(self.copied_bytes);
        let remaining_size_text =
            Self::format_bytes(self.total_bytes.saturating_sub(self.copied_bytes));
        let show_size_metric = self.total_bytes > 0 || self.copied_bytes > 0;
        let speed_text = format!("{:.1} MB/s", self.current_speed_mb_s);
        let phase_text = self.phase_text.clone();

        let metric = |label: &'static str, value: String| {
            div()
                .flex()
                .flex_col()
                .gap(px(2.0))
                .child(
                    div()
                        .text_size(px(font_size::LABEL))
                        .text_color(tokens.text.secondary)
                        .child(label),
                )
                .child(
                    div()
                        .font_family(fonts::MONO)
                        .text_size(px(font_size::COUNTER))
                        .font_weight(FontWeight::SEMIBOLD)
                        .text_color(tokens.text.primary)
                        .child(value),
                )
        };

        let monitor_top = div()
            .flex()
            .flex_row()
            .flex_wrap()
            .items_start()
            .justify_between()
            .gap(px(space::MD))
            .child(
                div()
                    .flex()
                    .flex_row()
                    .flex_wrap()
                    .items_start()
                    .gap(px(24.0))
                    .child(metric("已拷入", format!("{:03}", copied_count)))
                    .child(metric("已通过", format!("{:03}", self.verified_count)))
                    .child(metric("速率", speed_text))
                    .when(show_size_metric, |d| {
                        d.child(metric(
                            "已拷体量 / 预计剩余",
                            format!("{copied_size_text} / {remaining_size_text}"),
                        ))
                    }),
            )
            .child(
                div()
                    .flex()
                    .flex_row()
                    .items_center()
                    .px(px(10.0))
                    .py(px(4.0))
                    .rounded(px(radius::FULL))
                    .bg(tokens.status.success_subtle)
                    .border_1()
                    .border_color(tokens.status.success_border)
                    .text_size(px(font_size::CAPTION))
                    .font_weight(FontWeight::SEMIBOLD)
                    .text_color(tokens.status.success)
                    .child("源卡只读 · 不覆盖原名"),
            );

        // 监视卡：大计数 + 进度 + 操作 + 明细
        let telemetry_card = Card::new().child(
            div()
                .flex()
                .flex_col()
                .gap(px(space::SM))
                .child(monitor_top)
                .when(self.is_copying || self.copy_progress.is_some(), |d| {
                    d.child(ProgressLine::new(
                        "IngestOperationProgress",
                        self.copy_progress,
                    ))
                })
                .when(self.is_verifying || self.verify_progress.is_some(), |d| {
                    d.child(ProgressLine::new(
                        "IngestVerificationProgress",
                        self.verify_progress,
                    ))
                })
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
                                .text_size(px(font_size::CAPTION))
                                .text_color(tokens.text.secondary)
                                .child(phase_text),
                        )
                        .child(
                            div()
                                .flex()
                                .flex_row()
                                .flex_wrap()
                                .items_center()
                                .gap(px(space::SM))
                                .child(
                                    Button::new("IngestVerifyButton", "SHA-256 校验")
                                        .secondary()
                                        .icon(Icon::Shield)
                                        .busy(self.is_verifying)
                                        .disabled(
                                            busy || self.rows.is_empty()
                                                || !self.rows.iter().all(|r| r.can_verify()),
                                        )
                                        .on_click(cx.listener(|this, _, window, cx| {
                                            this.verify_current_rows(window, cx);
                                        })),
                                )
                                .child(
                                    Button::new("IngestCopyPathButton", "复制目标路径")
                                        .compact()
                                        .icon(Icon::Copy)
                                        .disabled(self.resolved_destination.is_empty())
                                        .on_click(cx.listener(|this, _, _, cx| {
                                            this.copy_destination_path(cx);
                                        })),
                                )
                                .child(
                                    Button::new("IngestOpenFolderButton", "打开目录")
                                        .compact()
                                        .icon(Icon::ExternalLink)
                                        .disabled(self.resolved_destination.is_empty())
                                        .on_click(cx.listener(|this, _, _, cx| {
                                            this.open_destination_folder(cx);
                                        })),
                                )
                                .child(
                                    Button::new("IngestGoSorterButton", "去素材整理")
                                        .compact()
                                        .icon(Icon::ArrowRight)
                                        .disabled(self.resolved_destination.is_empty())
                                        .on_click(cx.listener(|this, _, window, cx| {
                                            this.go_sorter(window, cx);
                                        })),
                                ),
                        ),
                ),
        );

        // 文件明细列表（支持按全部 / 异常筛选 + 单文件失败重试）
        let problem_count = self
            .rows
            .iter()
            .filter(|r| r.can_retry() || !r.error.is_empty())
            .count();
        let filter_idx = match self.row_filter {
            IngestRowFilter::All => 0,
            IngestRowFilter::Problems => 1,
        };

        let mut rows_col = div()
            .id("IngestLiveRows")
            .max_h(px(300.0))
            .overflow_y_scrollbar()
            .flex()
            .flex_col()
            .gap(px(6.0));

        let filtered: Vec<(usize, &mt_services::IngestFileRow)> = self
            .rows
            .iter()
            .enumerate()
            .filter(|(_, r)| match self.row_filter {
                IngestRowFilter::All => true,
                IngestRowFilter::Problems => r.can_retry() || !r.error.is_empty(),
            })
            .collect();

        if filtered.is_empty() {
            rows_col = rows_col.child(
                div()
                    .py(px(16.0))
                    .text_center()
                    .text_size(px(font_size::CAPTION))
                    .text_color(tokens.text.tertiary)
                    .child(if self.rows.is_empty() {
                        "尚无收卡文件记录，点击「开始安全收卡」或「恢复上次清单」。"
                    } else {
                        "当前筛选条件下无异常文件。"
                    }),
            );
        } else {
            for (orig_idx, r) in filtered.into_iter().take(200) {
                let tone = match r.state.as_str() {
                    "Verified" | "Copied" | "Skipped" => BadgeTone::Success,
                    "Failed" | "Corrupt" | "Conflict" | "Missing" | "Unsupported" => {
                        BadgeTone::Error
                    }
                    "Copying" => BadgeTone::Accent,
                    _ => BadgeTone::Neutral,
                };
                let state_zh = match r.state.as_str() {
                    "Pending" => "待拷贝",
                    "Copying" => "拷贝中",
                    "Copied" => "已拷贝",
                    "Verified" => "已校验",
                    "Skipped" => "已跳过",
                    "Failed" => "失败",
                    "Corrupt" => "校验失败",
                    "Conflict" => "同名冲突",
                    "Missing" => "副本缺失",
                    "Unsupported" => "不支持",
                    "Cancelled" => "已取消",
                    other => other,
                };
                let err_msg = (!r.error.is_empty()).then(|| r.error.clone());
                rows_col = rows_col.child(
                    div()
                        .id(("ingest-row", orig_idx))
                        .px(px(10.0))
                        .py(px(8.0))
                        .rounded(px(radius::CONTROL))
                        .bg(tokens.surface.inset)
                        .border_1()
                        .border_color(if r.can_retry() || !r.error.is_empty() {
                            tokens.status.error_border
                        } else {
                            tokens.border.subtle
                        })
                        .flex()
                        .flex_row()
                        .items_center()
                        .justify_between()
                        .gap(px(space::SM))
                        .child(
                            div()
                                .flex_1()
                                .min_w_0()
                                .flex()
                                .flex_col()
                                .gap(px(2.0))
                                .child(
                                    div()
                                        .truncate()
                                        .text_size(px(font_size::BODY))
                                        .text_color(tokens.text.primary)
                                        .child(r.relative_path.clone()),
                                )
                                .when_some(err_msg, |d, e| {
                                    d.child(
                                        div()
                                            .truncate()
                                            .text_size(px(font_size::CAPTION))
                                            .text_color(tokens.status.error)
                                            .child(e),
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
                                    div()
                                        .text_size(px(font_size::CAPTION))
                                        .text_color(tokens.text.tertiary)
                                        .child(Self::format_bytes(r.source_size)),
                                )
                                .child(Badge::new(state_zh, tone))
                                .when(r.can_retry() && !busy, |d| {
                                    d.child(
                                        Button::new(format!("IngestRetry-{orig_idx}"), "重试")
                                            .compact()
                                            .on_click(cx.listener(move |this, _, window, cx| {
                                                this.retry_row(orig_idx, window, cx);
                                            })),
                                    )
                                }),
                        ),
                );
            }
        }

        let details_card = Card::new().child(
            div()
                .flex()
                .flex_col()
                .gap(px(space::SM))
                .child(
                    div()
                        .flex()
                        .flex_row()
                        .items_center()
                        .justify_between()
                        .gap(px(space::SM))
                        .child(
                            div()
                                .text_size(px(font_size::CARD_TITLE))
                                .font_weight(FontWeight::SEMIBOLD)
                                .child(format!(
                                    "收卡明细（{} 项 · 跳过 XML {} / 缩略图 {} / 系统 {}）",
                                    self.rows.len(),
                                    self.skipped_xml,
                                    self.skipped_thumbs,
                                    self.skipped_system
                                )),
                        )
                        .child(
                            Segmented::new(
                                "IngestLiveFilterSegmented",
                                [
                                    format!("全部 ({})", self.rows.len()),
                                    format!("异常 ({problem_count})"),
                                ],
                                filter_idx,
                            )
                            .on_change(cx.listener(
                                |this, idx: &usize, _, cx| {
                                    this.row_filter = if *idx == 1 {
                                        IngestRowFilter::Problems
                                    } else {
                                        IngestRowFilter::All
                                    };
                                    cx.notify();
                                },
                            )),
                        ),
                )
                .child(rows_col),
        );

        let notice_el = self
            .status_notice
            .as_ref()
            .map(|(sev, title, msg)| InlineNotice::new(*sev, title.clone(), msg.clone()));

        // M13：收卡完成面板 350ms Reveal（原版 CompletionPanel）。
        let completion_card: Option<gpui_kit::AnyElement> = self.last_summary.as_ref().map(|s| {
            let title = if s.cancelled {
                "收卡已取消".to_string()
            } else if s.failed_count > 0 {
                format!("收卡完成，{} 项失败", s.failed_count)
            } else {
                "收卡完成".to_string()
            };
            let detail = format!(
                "已拷入 {} 项 · 失败 {} 项 · 跳过 XML {} / 缩略图 {} / 系统 {} · 用时 {:.1}s · 均速 {:.1} MB/s",
                s.copied_count,
                s.failed_count,
                s.skipped_xml,
                s.skipped_thumbnails,
                s.skipped_system,
                s.elapsed_secs,
                s.avg_mb_s
            );
            let tone = if s.failed_count > 0 {
                tokens.status.error
            } else if s.cancelled {
                tokens.status.warning
            } else {
                tokens.status.success
            };
            let reveal = Animation::new(Duration::from_millis(350))
                .with_easing(cubic_bezier(0.16, 1.0, 0.3, 1.0));
            div()
                .relative()
                .w_full()
                .child(
                    Card::new().child(
                        div()
                            .id("IngestCompletionPanel")
                            .flex()
                            .flex_col()
                            .gap(px(4.0))
                            .child(
                                div()
                                    .text_size(px(font_size::CARD_TITLE))
                                    .font_weight(FontWeight::SEMIBOLD)
                                    .text_color(tone)
                                    .child(title),
                            )
                            .child(
                                div()
                                    .text_size(px(font_size::CAPTION))
                                    .text_color(tokens.text.secondary)
                                    .child(detail),
                            )
                            .when(!s.manifest_path.is_empty(), |d| {
                                d.child(
                                    div()
                                        .text_size(px(font_size::CAPTION))
                                        .text_color(tokens.text.tertiary)
                                        .child(format!("清单：{}", s.manifest_path)),
                                )
                            }),
                    ),
                )
                .with_animation(
                    ElementId::Name(
                        format!("IngestCompletionReveal-{}-{}", s.manifest_path, s.copied_count)
                            .into(),
                    ),
                    reveal,
                    |el, t| el.top(px((1.0 - t) * 8.0)),
                )
                .into_any_element()
        });

        let focus_handle = self.focus_handle.clone();
        div()
            .id("IngestPage")
            .track_focus(&focus_handle)
            .size_full()
            .overflow_y_scrollbar()
            .on_drop(cx.listener(|this, paths: &ExternalPaths, _, cx| {
                this.apply_destination(paths.paths(), cx);
            }))
            .child(
                PageScaffold::new("收卡台")
                    .badge(Badge::new("只读原卡 · SHA-256", BadgeTone::Success))
                    .insets(PageId::Ingest.insets())
                    .actions([header_actions.into_any_element()])
                    .body(move |width| {
                        let content = if width == WidthClass::Wide {
                            div()
                                .flex()
                                .flex_row()
                                .items_start()
                                .gap(px(12.0))
                                .child(div().w(px(340.0)).flex_shrink_0().child(left_card))
                                .child(
                                    div()
                                        .flex_1()
                                        .min_w_0()
                                        .flex()
                                        .flex_col()
                                        .gap(px(12.0))
                                        .child(telemetry_card)
                                        .when_some(completion_card, |d, c| d.child(c))
                                        .child(details_card),
                                )
                        } else {
                            div()
                                .flex()
                                .flex_col()
                                .gap(px(12.0))
                                .child(left_card)
                                .child(telemetry_card)
                                .when_some(completion_card, |d, c| d.child(c))
                                .child(details_card)
                        };

                        div()
                            .flex()
                            .flex_col()
                            .gap(px(12.0))
                            .when_some(notice_el, |d, n| d.child(n))
                            .child(content)
                    }),
            )
    }
}
