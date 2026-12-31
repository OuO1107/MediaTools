use crate::pages::PageId;
use crate::pages::ingest::page::{IngestPage, IngestRowFilter};
use gpui_kit::{
    Context, ExternalPaths, FontWeight, InteractiveElement, IntoElement, ParentElement as _,
    Render, StatefulInteractiveElement, Styled as _, Window, div, prelude::FluentBuilder as _, px,
};
use mt_services::DiskSpaceLevel;
use mt_ui::{
    ActiveTokens as _, Badge, BadgeTone, Button, Card, Checkbox, Disclosure, EmptyState, Icon,
    InlineNotice, NoticeSeverity, PageScaffold, PathField, ProgressLine, ScrollableElement as _,
    Segmented, Switch, TextField, WidthClass, font_size, radius, space,
};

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

        // 存储卡选择卡片
        let mut drive_list = div()
            .id("IngestDriveSelector")
            .flex()
            .flex_row()
            .flex_wrap()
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
                        .min_w(px(210.0))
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

        let source_card = Card::new().child(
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
                                .child("源存储卡（严格只读，绝不改动原卡）"),
                        )
                        .child(
                            Button::new("IngestPickSourceButton", "手动选源目录")
                                .compact()
                                .icon(Icon::Folder)
                                .disabled(busy)
                                .on_click(
                                    cx.listener(|this, _, _, cx| this.pick_source_folder(cx)),
                                ),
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
                }),
        );

        // 目标目录与选项卡片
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

        let dest_card = Card::new().child(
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
                                .child("收卡目标与项目后缀"),
                        )
                        .when(self.custom_destination.is_some(), |d| {
                            d.child(
                                Button::new("IngestResetDestinationButton", "恢复自动模板")
                                    .ghost()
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
                        .flex()
                        .flex_row()
                        .flex_wrap()
                        .items_center()
                        .gap(px(space::MD))
                        .child(
                            div().flex_1().min_w(px(220.0)).child(TextField::new(
                                "IngestProjectSuffixBox",
                                &self.suffix_input,
                            )),
                        )
                        .child(
                            Switch::new(
                                "IngestCopyAndSortToggle",
                                self.copy_and_sort,
                                "拷贝后直接进入素材整理",
                            )
                            .disabled(busy)
                            .on_change(cx.listener(
                                |this, v: &bool, _, cx| {
                                    this.copy_and_sort = *v;
                                    cx.notify();
                                },
                            )),
                        ),
                )
                .when_some(space_banner, |d, b| d.child(b))
                .child(
                    Disclosure::new("IngestMoreOptions", "更多收卡选项", self.more_options_open)
                        .on_toggle(cx.listener(|this, open: &bool, _, cx| {
                            this.more_options_open = *open;
                            cx.notify();
                        }))
                        .child(
                            div()
                                .flex()
                                .flex_row()
                                .flex_wrap()
                                .gap(px(space::LG))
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
                        ),
                ),
        );

        // 执行、速度遥测与 SHA-256 校验区
        let telemetry_card = Card::new().child(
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
                                .flex()
                                .flex_row()
                                .items_center()
                                .gap(px(space::SM))
                                .child(
                                    Button::new("IngestStartButton", "开始安全收卡")
                                        .cta()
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
                                            .on_click(cx.listener(|this, _, _, cx| {
                                                this.cancel_active(cx);
                                            })),
                                    )
                                })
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
                                ),
                        )
                        .child(
                            div()
                                .flex()
                                .flex_row()
                                .flex_wrap()
                                .items_center()
                                .gap(px(space::SM))
                                .child(Badge::new(self.phase_text.clone(), BadgeTone::Accent))
                                .when(
                                    self.current_speed_mb_s > 0.1 || self.peak_speed_mb_s > 0.1,
                                    |d| {
                                        d.child(Badge::new(
                                            format!(
                                                "{:.1} MB/s · 峰值 {:.1} MB/s",
                                                self.current_speed_mb_s, self.peak_speed_mb_s
                                            ),
                                            BadgeTone::Neutral,
                                        ))
                                    },
                                )
                                .child(Badge::new(
                                    format!("已校验 {}/{}", self.verified_count, self.rows.len()),
                                    if self.verified_failed_count > 0 {
                                        BadgeTone::Error
                                    } else {
                                        BadgeTone::Success
                                    },
                                )),
                        ),
                )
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
                        .gap(px(space::SM))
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
                    .subtitle("只读安全拷贝存储卡素材，实时吞吐遥测、断点恢复与全量 SHA-256 校验")
                    .badge(Badge::new("只读原卡 · SHA-256", BadgeTone::Success))
                    .insets(PageId::Ingest.insets())
                    .actions([header_actions.into_any_element()])
                    .body(move |width| {
                        let top_section = if width == WidthClass::Wide {
                            div()
                                .flex()
                                .flex_row()
                                .items_start()
                                .gap(px(space::MD))
                                .child(div().flex_1().child(source_card))
                                .child(div().flex_1().child(dest_card))
                        } else {
                            div()
                                .flex()
                                .flex_col()
                                .gap(px(space::MD))
                                .child(source_card)
                                .child(dest_card)
                        };

                        div()
                            .flex()
                            .flex_col()
                            .gap(px(space::MD))
                            .when_some(notice_el, |d, n| d.child(n))
                            .child(top_section)
                            .child(telemetry_card)
                            .child(details_card)
                    }),
            )
    }
}
