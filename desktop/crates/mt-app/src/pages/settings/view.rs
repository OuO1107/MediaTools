use crate::app_state::{APP_VERSION, AppState};
use crate::pages::settings::page::{OPEN_SOURCE_CREDITS, SettingsPage, SettingsSection};
use gpui_kit::base::animation::cubic_bezier;
use gpui_kit::{
    Animation, AnimationExt, Context, CursorStyle, ElementId, FontWeight, InteractiveElement,
    IntoElement, ParentElement as _, Render, Role, SharedString, StatefulInteractiveElement,
    Styled as _, TestSupportExt as _, Window, canvas, div, prelude::FluentBuilder as _, px,
};
use mt_services::{McpConnectionStatus, UpdateCheckState};
use mt_ui::{
    ACCENT_PRESETS, ActiveTokens as _, Badge, BadgeTone, Button, Card, ColorField, Disclosure,
    Icon, InlineNotice, NoticeSeverity, PageScaffold, PathField, ProgressLine,
    SETTINGS_CONTENT_WIDTH, Segmented, Select, SettingRow, Switch, TextField, font_size, layout,
    radius, space,
};
use std::time::Duration;

fn format_cache_size(bytes: u64) -> String {
    let mb = bytes as f64 / (1024.0 * 1024.0);
    if mb >= 1.0 {
        format!("{mb:.1} MB")
    } else {
        format!("{:.0} KB", bytes as f64 / 1024.0)
    }
}

impl SettingsPage {
    fn section_header(
        section: SettingsSection,
        active: bool,
        badge: Option<Badge>,
        cx: &mut Context<Self>,
    ) -> impl IntoElement {
        let tokens = *cx.tokens();
        div()
            .flex()
            .flex_row()
            .items_center()
            .justify_between()
            .pb(px(10.0))
            .child(
                div()
                    .flex()
                    .flex_row()
                    .items_center()
                    .gap(px(8.0))
                    .when(active, |d| {
                        d.child(
                            div()
                                .w(px(3.0))
                                .h(px(14.0))
                                .rounded(px(radius::FULL))
                                .bg(tokens.accent.base),
                        )
                    })
                    .child(
                        div()
                            .text_size(px(font_size::CARD_TITLE))
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(tokens.text.primary)
                            .child(section.title()),
                    ),
            )
            .when_some(badge, |d, b| d.child(b))
    }

    fn theme_preview_card(
        &self,
        id: &'static str,
        label: &'static str,
        mode: &'static str,
        icon: Icon,
        cx: &mut Context<Self>,
    ) -> impl IntoElement {
        let tokens = *cx.tokens();
        let selected = self.doc.theme_mode().eq_ignore_ascii_case(mode);
        div()
            .id(id)
            .test_support()
            .role(Role::Button)
            .accessibility_id(id)
            .aria_label(label)
            .flex_1()
            .min_w(px(130.0))
            .p(px(12.0))
            .rounded(px(radius::INNER))
            .cursor(CursorStyle::PointingHand)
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
            .hover(move |s| s.border_color(tokens.border.strong))
            .flex()
            .flex_row()
            .items_center()
            .gap(px(8.0))
            .on_click(cx.listener(move |this, _, _, cx| {
                this.set_theme_mode(mode, cx);
            }))
            .child(icon.element(16.0).text_color(if selected {
                tokens.accent.text
            } else {
                tokens.text.secondary
            }))
            .child(
                div()
                    .text_size(px(font_size::BODY))
                    .font_weight(if selected {
                        FontWeight::SEMIBOLD
                    } else {
                        FontWeight::NORMAL
                    })
                    .text_color(tokens.text.primary)
                    .child(label),
            )
    }
}

impl Render for SettingsPage {
    fn render(&mut self, window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let tokens = *cx.tokens();
        let win_w = f32::from(window.viewport_size().width);
        let show_jump_rail = win_w >= 840.0;
        let active_section = self.active_section;

        let ro_notice = self.read_only_error.as_ref().map(|err| {
            InlineNotice::new(
                NoticeSeverity::Error,
                "配置文件只读保护",
                format!("读取原 settings.json 失败（{err}），已阻止覆盖写入以防丢失配置。"),
            )
        });

        // 顶部独立卡片：媒体解析账号 + 缩略图缓存清理
        let thumb_note = format!(
            "当前共 {} 个缩略图文件（{}）",
            self.thumb_cache.file_count,
            format_cache_size(self.thumb_cache.total_bytes)
        );
        let parser_card = Card::new()
            .child(
                SettingRow::new(
                    "SettingsParserAccountRow",
                    "飞解析账号状态",
                    Button::new(
                        "ParserAccountManage",
                        if self.has_parser_account {
                            "查看账号"
                        } else {
                            "管理账号"
                        },
                    )
                    .compact()
                    .on_click(cx.listener(|this, _, window, cx| {
                        this.manage_parser_account(window, cx);
                    })),
                )
                .note(if self.has_parser_account {
                    "本机已加密保存登录态（DPAPI）"
                } else {
                    "未登录，可在媒体解析页配置"
                }),
            )
            .child(
                SettingRow::new(
                    "SettingsThumbCacheRow",
                    "媒体解析缩略图缓存",
                    Button::new("SettingsClearParserThumbCache", "清理缓存")
                        .compact()
                        .disabled(self.thumb_cache.file_count == 0)
                        .on_click(cx.listener(|this, _, window, cx| {
                            this.clear_parser_thumb_cache(window, cx);
                        })),
                )
                .note(thumb_note)
                .divider(false),
            );

        // 1. 应用更新
        let channel_ix = usize::from(self.doc.update_channel().eq_ignore_ascii_case("Preview"));
        let update_notice = self.update_result.as_ref().map(|res| {
            let sev = match res.state {
                UpdateCheckState::Available => NoticeSeverity::Info,
                UpdateCheckState::UpToDate => NoticeSeverity::Success,
                UpdateCheckState::Error => NoticeSeverity::Error,
            };
            let mut n = InlineNotice::new(
                sev,
                if res.state == UpdateCheckState::Available {
                    format!(
                        "发现新版本 {}",
                        res.latest_version.as_deref().unwrap_or_default()
                    )
                } else {
                    "更新检查结果".to_string()
                },
                res.message.clone(),
            );
            if res.state == UpdateCheckState::Available && res.download_uri.is_some() {
                n = n.action(
                    Button::new("SettingsUpdateOpenDownload", "下载更新包")
                        .compact()
                        .on_click(cx.listener(|this, _, _, cx| {
                            this.open_update_download(cx);
                        })),
                );
            }
            n
        });
        let update_section = Card::new()
            .child(Self::section_header(
                SettingsSection::Update,
                active_section == SettingsSection::Update,
                Some(Badge::new(format!("v{APP_VERSION}"), BadgeTone::Accent)),
                cx,
            ))
            .when_some(update_notice, |c, n| c.child(div().pb(px(8.0)).child(n)))
            .child(
                SettingRow::new(
                    "SettingsCheckUpdateRow",
                    "检查应用更新",
                    div()
                        .flex()
                        .flex_row()
                        .items_center()
                        .gap(px(space::SM))
                        .when(
                            self.update_result
                                .as_ref()
                                .is_some_and(|r| r.state == UpdateCheckState::Available),
                            |d| {
                                d.child(
                                    Button::new("SettingsSkipUpdate", "跳过此版")
                                        .ghost()
                                        .on_click(cx.listener(|this, _, _, cx| {
                                            this.skip_latest_version(cx);
                                        })),
                                )
                            },
                        )
                        .child(
                            Button::new("SettingsCheckUpdateBtn", "立即检查")
                                .primary()
                                .busy(self.is_checking_update)
                                .on_click(cx.listener(|this, _, _, cx| {
                                    this.check_updates_now(cx);
                                })),
                        ),
                )
                .note("GPUI 预览版独立走尝鲜包通道，不会自动覆盖正式版。"),
            )
            .child(
                SettingRow::new(
                    "SettingsUpdateChannelRow",
                    "更新通道",
                    div().w(px(180.0)).child(
                        Segmented::new("SettingsUpdateChannel", ["稳定版", "预览版"], channel_ix)
                            .on_change(cx.listener(|this, ix: &usize, _, cx| {
                                let ch = if *ix == 1 { "Preview" } else { "Stable" };
                                this.update_doc_and_save(
                                    move |d| d.set_update_channel(ch),
                                    false,
                                    cx,
                                );
                            })),
                    ),
                )
                .note("预览版包含最新功能体验，稳定版仅推送正式发布。"),
            )
            .child(
                SettingRow::new(
                    "SettingsAutoCheckRow",
                    "启动时自动检查更新",
                    Switch::new(
                        "SettingsAutoCheckUpdates",
                        self.doc.auto_check_updates(),
                        "",
                    )
                    .on_change(cx.listener(|this, next: &bool, _, cx| {
                        let v = *next;
                        this.update_doc_and_save(move |d| d.set_auto_check_updates(v), false, cx);
                    })),
                )
                .keep_inline(true),
            )
            .child(
                SettingRow::new(
                    "SettingsAutoInstallRow",
                    "下载完成后自动静默安装",
                    Switch::new(
                        "SettingsAutoInstallUpdates",
                        self.doc.auto_install_updates(),
                        "",
                    )
                    .on_change(cx.listener(|this, next: &bool, _, cx| {
                        let v = *next;
                        this.update_doc_and_save(move |d| d.set_auto_install_updates(v), false, cx);
                    })),
                )
                .keep_inline(true),
            )
            .child(
                SettingRow::new(
                    "SettingsUpdateIntervalRow",
                    "自动检查周期",
                    div()
                        .w(px(160.0))
                        .child(Select::new("SettingsUpdateInterval", &self.interval_select)),
                )
                .divider(false),
            );

        // 2. 外观与常规
        let follow_accent = self.doc.follow_accent_color();
        let custom_accent = self.doc.custom_accent_color();
        let appearance_section = Card::new()
            .child(Self::section_header(
                SettingsSection::Appearance,
                active_section == SettingsSection::Appearance,
                None,
                cx,
            ))
            .child(
                div()
                    .flex()
                    .flex_row()
                    .flex_wrap()
                    .gap(px(space::SM))
                    .pb(px(12.0))
                    .child(self.theme_preview_card(
                        "SettingsThemeSystem",
                        "跟随系统",
                        "System",
                        Icon::ThemeToggle,
                        cx,
                    ))
                    .child(self.theme_preview_card(
                        "SettingsThemeLight",
                        "浅色",
                        "Light",
                        Icon::Sun,
                        cx,
                    ))
                    .child(self.theme_preview_card(
                        "SettingsThemeDark",
                        "深色",
                        "Dark",
                        Icon::Moon,
                        cx,
                    )),
            )
            .child(
                SettingRow::new(
                    "SettingsFollowAccentRow",
                    "跟随 Windows 系统强调色",
                    Switch::new("SettingsFollowAccent", follow_accent, "").on_change(cx.listener(
                        |this, next: &bool, _, cx| {
                            this.set_follow_accent(*next, cx);
                        },
                    )),
                )
                .keep_inline(true),
            )
            .child(
                div()
                    .py(px(10.0))
                    .border_b_1()
                    .border_color(tokens.border.subtle)
                    .child(
                        ColorField::new("SettingsCustomAccent", &self.accent_input, custom_accent)
                            .presets(&ACCENT_PRESETS)
                            .error(self.accent_error.clone())
                            .disabled(follow_accent)
                            .on_pick_preset(cx.listener(|this, hex: &SharedString, window, cx| {
                                this.pick_accent_preset(hex.clone(), window, cx);
                            })),
                    ),
            )
            .child(
                SettingRow::new(
                    "SettingsUiFontRow",
                    "界面字体（DirectWrite）",
                    div()
                        .w(px(240.0))
                        .child(Select::new("SettingsUiFont", &self.font_select)),
                )
                .note(if self.font_restart_hint {
                    "已保存字体设置，部分已打开控件将在重启应用后完全生效。"
                } else {
                    "读取本机 DirectWrite 字体列表，默认使用 Segoe UI Variable。"
                }),
            )
            .child(
                SettingRow::new(
                    "SettingsStartupRow",
                    "随 Windows 开机自动启动",
                    Switch::new(
                        "SettingsStartWithWindows",
                        self.doc.start_with_windows(),
                        "",
                    )
                    .on_change(cx.listener(|this, next: &bool, _, cx| {
                        this.toggle_start_with_windows(*next, cx);
                    })),
                )
                .note("通过 Windows 任务计划程序注册（无 UAC 弹窗）")
                .keep_inline(true),
            )
            .child(
                SettingRow::new(
                    "SettingsStartMinimizedRow",
                    "开机自启后最小化到托盘",
                    Switch::new("SettingsStartMinimized", self.doc.start_minimized(), "")
                        .disabled(!self.doc.start_with_windows())
                        .on_change(cx.listener(|this, next: &bool, _, cx| {
                            let v = *next;
                            this.update_doc_and_save(move |d| d.set_start_minimized(v), false, cx);
                        })),
                )
                .keep_inline(true),
            )
            .child(
                SettingRow::new(
                    "SettingsCloseToTrayRow",
                    "关闭窗口时最小化到系统托盘",
                    Switch::new(
                        "SettingsCloseToTray",
                        self.doc.minimize_to_tray_on_close(),
                        "",
                    )
                    .on_change(cx.listener(|this, next: &bool, _, cx| {
                        let v = *next;
                        this.update_doc_and_save(
                            move |d| d.set_minimize_to_tray_on_close(v),
                            false,
                            cx,
                        );
                    })),
                )
                .keep_inline(true),
            )
            .child(
                SettingRow::new(
                    "SettingsGpuRow",
                    "启用 GPU 硬件加速（LUT / ONNX 推理）",
                    Switch::new(
                        "SettingsGpuAcceleration",
                        self.doc.gpu_acceleration_enabled(),
                        "",
                    )
                    .on_change(cx.listener(|this, next: &bool, _, cx| {
                        let v = *next;
                        this.update_doc_and_save(
                            move |d| d.set_gpu_acceleration_enabled(v),
                            false,
                            cx,
                        );
                    })),
                )
                .keep_inline(true)
                .divider(false),
            );

        // 3. 外部工具（6 项）
        let ready_count = self.tools.iter().filter(|t| t.ready).count();
        let total_tools = self.tools.len();
        let tools_snapshot = self.tools.clone();
        let downloads_snapshot = self.tool_downloads.clone();

        let mut tools_list = div().flex().flex_col().gap(px(space::SM));
        for tool in tools_snapshot {
            let tid = tool.def.id.clone();
            let dl = downloads_snapshot.get(&tid).cloned();
            let choose_id: SharedString = format!("SettingsToolChoose-{tid}").into();
            let download_id: SharedString = format!("SettingsToolDownload-{tid}").into();
            let cancel_id: SharedString = format!("SettingsToolCancel-{tid}").into();
            let open_id: SharedString = format!("SettingsToolOpen-{tid}").into();
            let official_id: SharedString = format!("SettingsToolOfficial-{tid}").into();
            let prog_id: SharedString = format!("SettingsToolProgress-{tid}").into();

            let tid_choose = tid.clone();
            let tid_dl = tid.clone();
            let tid_cancel = tid.clone();
            let path_for_open = tool.path.clone().unwrap_or_default();
            let official_url = tool.def.official_url.clone();

            let subtitle = if let Some(d) = &dl {
                d.stage.clone()
            } else if let Some(p) = &tool.path {
                match &tool.detected_version {
                    Some(v) if !v.is_empty() => format!("{v} · {p}"),
                    _ => p.clone(),
                }
            } else {
                format!(
                    "目标版本 {} · 尚未安装（可自动下载或手动指定）",
                    tool.def.version
                )
            };

            let row_card = div()
                .p(px(12.0))
                .rounded(px(radius::INNER))
                .bg(tokens.surface.inset)
                .border_1()
                .border_color(tokens.border.subtle)
                .flex()
                .flex_col()
                .gap(px(8.0))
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
                                .flex_1()
                                .min_w(px(220.0))
                                .flex()
                                .flex_col()
                                .gap(px(2.0))
                                .child(
                                    div()
                                        .flex()
                                        .flex_row()
                                        .items_center()
                                        .gap(px(8.0))
                                        .child(
                                            div()
                                                .text_size(px(font_size::BODY))
                                                .font_weight(FontWeight::SEMIBOLD)
                                                .text_color(tokens.text.primary)
                                                .child(tool.def.display_name.clone()),
                                        )
                                        .child(Badge::new(
                                            if dl.is_some() {
                                                "下载中"
                                            } else if tool.ready {
                                                "已就绪"
                                            } else {
                                                "未安装"
                                            },
                                            if dl.is_some() {
                                                BadgeTone::Info
                                            } else if tool.ready {
                                                BadgeTone::Success
                                            } else {
                                                BadgeTone::Warning
                                            },
                                        )),
                                )
                                .child(
                                    div()
                                        .w_full()
                                        .overflow_hidden()
                                        .text_ellipsis()
                                        .whitespace_nowrap()
                                        .text_size(px(font_size::CAPTION))
                                        .text_color(tokens.text.tertiary)
                                        .child(subtitle),
                                ),
                        )
                        .child(
                            div()
                                .flex()
                                .flex_row()
                                .flex_wrap()
                                .items_center()
                                .gap(px(6.0))
                                .when(dl.is_some(), |d| {
                                    let tc = tid_cancel.clone();
                                    d.child(Button::new(cancel_id, "取消").danger().on_click(
                                        cx.listener(move |this, _, _, cx| {
                                            this.cancel_tool_download(&tc, cx);
                                        }),
                                    ))
                                })
                                .when(dl.is_none(), |d| {
                                    let tch = tid_choose.clone();
                                    let tdl = tid_dl.clone();
                                    let po = path_for_open.clone();
                                    let ou = official_url.clone();
                                    d.child(Button::new(choose_id, "选择文件").compact().on_click(
                                        cx.listener(move |this, _, window, cx| {
                                            this.pick_tool_file(tch.clone(), window, cx);
                                        }),
                                    ))
                                    .when(!tool.def.download_url.is_empty(), |dd| {
                                        dd.child(
                                            Button::new(
                                                download_id,
                                                if tool.ready {
                                                    "重新下载"
                                                } else {
                                                    "下载安装"
                                                },
                                            )
                                            .compact()
                                            .icon(Icon::Download)
                                            .on_click(
                                                cx.listener(move |this, _, _, cx| {
                                                    this.download_tool(tdl.clone(), cx);
                                                }),
                                            ),
                                        )
                                    })
                                    .when(!po.is_empty(), |dd| {
                                        dd.child(Button::new(open_id, "定位").ghost().on_click(
                                            cx.listener(move |this, _, _, cx| {
                                                this.open_tool_location(&po, cx);
                                            }),
                                        ))
                                    })
                                    .when(
                                        !ou.is_empty(),
                                        |dd| {
                                            dd.child(
                                                Button::new(official_id, "官网").ghost().on_click(
                                                    cx.listener(move |this, _, _, cx| {
                                                        this.open_url(&ou, cx);
                                                    }),
                                                ),
                                            )
                                        },
                                    )
                                }),
                        ),
                )
                .when_some(dl, |d, state| {
                    d.child(ProgressLine::new(prog_id, state.percent))
                });

            tools_list = tools_list.child(row_card);
        }

        let tools_section = Card::new()
            .child(
                div()
                    .flex()
                    .flex_row()
                    .items_center()
                    .justify_between()
                    .pb(px(10.0))
                    .child(Self::section_header(
                        SettingsSection::Tools,
                        active_section == SettingsSection::Tools,
                        Some(Badge::new(
                            format!("{ready_count}/{total_tools} 已就绪"),
                            if ready_count == total_tools && total_tools > 0 {
                                BadgeTone::Success
                            } else {
                                BadgeTone::Neutral
                            },
                        )),
                        cx,
                    ))
                    .child(
                        Button::new("SettingsRescanTools", "重新扫描")
                            .compact()
                            .icon(Icon::RefreshCw)
                            .busy(self.is_scanning_tools)
                            .on_click(cx.listener(|this, _, window, cx| {
                                this.refresh_dynamic_state(window, cx);
                            })),
                    ),
            )
            .child(tools_list);

        // 4. 工作区与命名
        let workspace_section = Card::new()
            .child(Self::section_header(
                SettingsSection::Workspace,
                active_section == SettingsSection::Workspace,
                None,
                cx,
            ))
            .child(
                SettingRow::new(
                    "SettingsIngestRootRow",
                    "收卡台默认目标根目录",
                    div().w(px(360.0)).child(
                        PathField::new("SettingsIngestRoot", self.doc.ingest_root())
                            .placeholder("未设置")
                            .on_choose(
                                "SettingsIngestRootChoose",
                                "选择",
                                cx.listener(|this, _, window, cx| {
                                    this.pick_workspace_dir(
                                        "选择收卡台默认根目录",
                                        |d, s| d.set_ingest_root(s),
                                        window,
                                        cx,
                                    );
                                }),
                            )
                            .on_reset(
                                "SettingsIngestRootReset",
                                cx.listener(|this, _, _, cx| {
                                    this.update_doc_and_save(|d| d.set_ingest_root(""), false, cx);
                                }),
                            ),
                    ),
                )
                .note("导入存储卡时自动作为首选目标位置。"),
            )
            .child(
                SettingRow::new(
                    "SettingsIngestTemplateRow",
                    "收卡目录命名模板",
                    div().w(px(320.0)).child(
                        TextField::new("SettingsIngestTemplate", &self.ingest_template_input)
                            .error(self.ingest_tpl_error.clone()),
                    ),
                )
                .note(
                    self.ingest_tpl_preview
                        .as_ref()
                        .map(|p| format!("示例预览：{p}"))
                        .unwrap_or_else(|| "可用变量：{年份}、{月份}、{日期}、{项目}".into()),
                ),
            )
            .child(SettingRow::new(
                "SettingsDraftRootRow",
                "剪映草稿目录",
                div().w(px(360.0)).child(
                    PathField::new("SettingsDraftRoot", self.doc.draft_root())
                        .placeholder("自动探测剪映默认目录")
                        .on_choose(
                            "SettingsDraftRootChoose",
                            "选择",
                            cx.listener(|this, _, window, cx| {
                                this.pick_workspace_dir(
                                    "选择剪映草稿根目录",
                                    |d, s| d.set_draft_root(s),
                                    window,
                                    cx,
                                );
                            }),
                        )
                        .on_reset(
                            "SettingsDraftRootReset",
                            cx.listener(|this, _, _, cx| {
                                this.update_doc_and_save(|d| d.set_draft_root(""), false, cx);
                            }),
                        ),
                ),
            ))
            .child(SettingRow::new(
                "SettingsLutFolderRow",
                "LUT 预设目录",
                div().w(px(360.0)).child(
                    PathField::new("SettingsLutFolder", self.doc.lut_folder())
                        .placeholder("未指定默认 .cube 目录")
                        .on_choose(
                            "SettingsLutFolderChoose",
                            "选择",
                            cx.listener(|this, _, window, cx| {
                                this.pick_workspace_dir(
                                    "选择默认 LUT 文件夹",
                                    |d, s| d.set_lut_folder(s),
                                    window,
                                    cx,
                                );
                            }),
                        )
                        .on_reset(
                            "SettingsLutFolderReset",
                            cx.listener(|this, _, _, cx| {
                                this.update_doc_and_save(|d| d.set_lut_folder(""), false, cx);
                            }),
                        ),
                ),
            ))
            .child(SettingRow::new(
                "SettingsHorizFolderRow",
                "素材整理 · 横版目录名",
                div().w(px(220.0)).child(
                    TextField::new("SettingsHorizFolder", &self.horiz_folder_input)
                        .error(self.horiz_folder_error.clone()),
                ),
            ))
            .child(
                SettingRow::new(
                    "SettingsVertFolderRow",
                    "素材整理 · 竖版目录名",
                    div().w(px(220.0)).child(
                        TextField::new("SettingsVertFolder", &self.vert_folder_input)
                            .error(self.vert_folder_error.clone()),
                    ),
                )
                .divider(false),
            );

        // 5. 配置备份与迁移
        let invalid_paths = self.invalid_import_paths.clone();
        let backup_section = Card::new()
            .child(Self::section_header(
                SettingsSection::Backup,
                active_section == SettingsSection::Backup,
                None,
                cx,
            ))
            .when_some(self.first_backup_path.clone(), |c, bp| {
                c.child(div().pb(px(8.0)).child(InlineNotice::new(
                    NoticeSeverity::Info,
                    "已自动保留 WinUI 原始设置备份",
                    format!("首次启动 GPUI 前已备份原 settings.json：{bp}"),
                )))
            })
            .child(
                SettingRow::new(
                    "SettingsBackupActionsRow",
                    "导出或导入全部配置",
                    div()
                        .flex()
                        .flex_row()
                        .flex_wrap()
                        .items_center()
                        .gap(px(space::SM))
                        .child(
                            Button::new("SettingsExportBackup", "导出备份")
                                .secondary()
                                .on_click(cx.listener(|this, _, window, cx| {
                                    this.export_backup(window, cx);
                                })),
                        )
                        .child(
                            Button::new("SettingsImportBackup", "导入备份")
                                .secondary()
                                .on_click(cx.listener(|this, _, window, cx| {
                                    this.import_backup(window, cx);
                                })),
                        )
                        .child(
                            Button::new("SettingsRollbackBackup", "回滚上次导入")
                                .danger()
                                .disabled(!self.can_rollback)
                                .on_click(cx.listener(|this, _, window, cx| {
                                    this.rollback_import(window, cx);
                                })),
                        ),
                )
                .note("导出文件包含当前偏好、水印预设与本机加密凭据，请勿发给他人。")
                .divider(!invalid_paths.is_empty()),
            )
            .when(!invalid_paths.is_empty(), |c| {
                let mut list = div().flex().flex_col().gap(px(4.0)).pt(px(8.0)).child(
                    div()
                        .text_size(px(font_size::LABEL))
                        .font_weight(FontWeight::SEMIBOLD)
                        .text_color(tokens.status.warning)
                        .child(format!(
                            "以下 {} 个导入路径在本机不存在，请重新指定：",
                            invalid_paths.len()
                        )),
                );
                for item in invalid_paths {
                    list = list.child(
                        div()
                            .text_size(px(font_size::CAPTION))
                            .text_color(tokens.text.secondary)
                            .child(format!("• {}：{}", item.label, item.path)),
                    );
                }
                c.child(list)
            });

        // 6. AI 与 MCP 接入
        let mcp_tone = match &self.mcp_status {
            McpConnectionStatus::Connected { .. } => BadgeTone::Success,
            McpConnectionStatus::Waiting => BadgeTone::Info,
            McpConnectionStatus::Disabled => BadgeTone::Neutral,
        };
        let ai_section = Card::new()
            .child(Self::section_header(
                SettingsSection::AiAccess,
                active_section == SettingsSection::AiAccess,
                Some(Badge::new(self.mcp_status.label(), mcp_tone)),
                cx,
            ))
            .child(
                SettingRow::new(
                    "SettingsAiAccessRow",
                    "允许本地 AI 客户端通过 MCP 调用 MediaTools",
                    Switch::new("SettingsAiAccessEnabled", self.doc.ai_access_enabled(), "")
                        .on_change(cx.listener(|this, next: &bool, _, cx| {
                            let v = *next;
                            this.update_doc_and_save(
                                move |d| d.set_ai_access_enabled(v),
                                false,
                                cx,
                            );
                            this.refresh_mcp_status(cx);
                        })),
                )
                .note("开启后支持 Claude Code / Codex 等通过 stdio 模式调用 9 项内置工具。")
                .keep_inline(true),
            )
            .child(
                div()
                    .pt(px(10.0))
                    .flex()
                    .flex_row()
                    .flex_wrap()
                    .items_center()
                    .gap(px(space::SM))
                    .child(
                        Button::new("SettingsCopyAiPrompt", "复制 AI 接入提示词")
                            .compact()
                            .icon(Icon::Copy)
                            .on_click(cx.listener(|this, _, _, cx| {
                                this.copy_mcp_snippet("prompt", cx);
                            })),
                    )
                    .child(
                        Button::new("SettingsCopyMcpJson", "复制 MCP JSON")
                            .compact()
                            .icon(Icon::Copy)
                            .on_click(cx.listener(|this, _, _, cx| {
                                this.copy_mcp_snippet("json", cx);
                            })),
                    )
                    .child(
                        Button::new("SettingsCopyMcpCli", "复制 CLI 命令")
                            .compact()
                            .icon(Icon::Copy)
                            .on_click(cx.listener(|this, _, _, cx| {
                                this.copy_mcp_snippet("cli", cx);
                            })),
                    )
                    .child(
                        Button::new("SettingsExportMcpSkill", "导出 SKILL.md")
                            .compact()
                            .icon(Icon::Download)
                            .on_click(cx.listener(|this, _, window, cx| {
                                this.export_mcp_skill(window, cx);
                            })),
                    )
                    .child(
                        Button::new("SettingsRefreshMcp", "刷新状态")
                            .ghost()
                            .on_click(cx.listener(|this, _, _, cx| {
                                this.refresh_mcp_status(cx);
                            })),
                    ),
            );

        // 7. 关于
        let mut credits_col = div().flex().flex_col().gap(px(4.0));
        for (name, desc) in OPEN_SOURCE_CREDITS {
            credits_col = credits_col.child(
                div()
                    .text_size(px(font_size::CAPTION))
                    .text_color(tokens.text.secondary)
                    .child(format!("{name} — {desc}")),
            );
        }

        let about_section = Card::new()
            .child(Self::section_header(
                SettingsSection::About,
                active_section == SettingsSection::About,
                Some(Badge::new("GPUI 预览版", BadgeTone::Accent)),
                cx,
            ))
            .child(
                SettingRow::new(
                    "SettingsAboutLinksRow",
                    "数据目录与快捷键",
                    div()
                        .flex()
                        .flex_row()
                        .flex_wrap()
                        .items_center()
                        .gap(px(space::SM))
                        .child(
                            Button::new("SettingsOpenConfigDir", "打开配置目录")
                                .compact()
                                .on_click(cx.listener(|this, _, _, cx| {
                                    this.open_config_dir(cx);
                                })),
                        )
                        .child(
                            Button::new("SettingsOpenLogsDir", "打开日志目录")
                                .compact()
                                .on_click(cx.listener(|this, _, _, cx| {
                                    this.open_logs_dir(cx);
                                })),
                        )
                        .child(
                            Button::new("SettingsOpenShortcuts", "快捷键速查")
                                .compact()
                                .on_click(|_, _, cx| {
                                    AppState::open_shortcuts(cx);
                                }),
                        ),
                )
                .note("与 WinUI 版共用 settings.json，未识别字段完整保留。"),
            )
            .child(
                div().pt(px(8.0)).child(
                    Disclosure::new(
                        "SettingsCreditsDisclosure",
                        "开源组件致谢（14 项）",
                        self.credits_open,
                    )
                    .on_toggle(cx.listener(|this, open: &bool, _, cx| {
                        this.credits_open = *open;
                        cx.notify();
                    }))
                    .child(credits_col),
                ),
            );

        // 左侧 7 分区锚点导览栏（宽 172px，<840px 自动隐藏）
        let jump_rail = show_jump_rail.then(|| {
            let mut rail = div()
                .w(px(172.0))
                .flex_shrink_0()
                .pr(px(10.0))
                .border_r_1()
                .border_color(tokens.border.subtle)
                .flex()
                .flex_col()
                .gap(px(4.0));
            for sec in SettingsSection::ALL {
                let is_active = sec == active_section;
                let id = sec.jump_id();
                rail = rail.child(
                    div()
                        .id(ElementId::Name(id.into()))
                        .test_support()
                        .role(Role::Button)
                        .accessibility_id(id)
                        .aria_label(sec.title())
                        .px(px(10.0))
                        .py(px(7.0))
                        .rounded(px(radius::CONTROL))
                        .cursor(CursorStyle::PointingHand)
                        .bg(if is_active {
                            tokens.accent.subtle
                        } else {
                            tokens.surface.hover.opacity(0.0)
                        })
                        .border_1()
                        .border_color(if is_active {
                            tokens.accent.border
                        } else {
                            tokens.border.subtle.opacity(0.0)
                        })
                        .hover(move |s| s.bg(tokens.surface.hover))
                        .text_size(px(font_size::BUTTON))
                        .font_weight(if is_active {
                            FontWeight::SEMIBOLD
                        } else {
                            FontWeight::NORMAL
                        })
                        .text_color(if is_active {
                            tokens.accent.text
                        } else {
                            tokens.text.secondary
                        })
                        .on_click(cx.listener(move |this, _, _, cx| {
                            this.select_section(sec, cx);
                        }))
                        .child(sec.title()),
                );
            }
            rail
        });

        let origin_y_cell = self.content_origin_y.clone();
        let origin_probe = canvas(
            move |bounds, _, _| {
                origin_y_cell.set(f32::from(bounds.top()));
            },
            |_, _, _, _| {},
        )
        .absolute()
        .inset_0();

        let wrap_section = |sec: SettingsSection, inner: Card| {
            let offsets = self.section_offsets.clone();
            let origin = self.content_origin_y.clone();
            let idx = sec.index();
            let probe = canvas(
                move |bounds, _, _| {
                    let rel_y = (f32::from(bounds.top()) - origin.get()).max(0.0);
                    offsets.borrow_mut()[idx] = rel_y;
                },
                |_, _, _, _| {},
            )
            .absolute()
            .inset_0();
            // M12：设置分区 300ms Reveal，前 2 项 0ms，从第 3 项起每项 +40ms，上限 80ms。
            let delay_ms = (idx.saturating_sub(1).min(2) as u64) * 40;
            let total_ms = (delay_ms + 300) as f32;
            let ease = cubic_bezier(0.16, 1.0, 0.3, 1.0);
            let reveal =
                Animation::new(Duration::from_millis(delay_ms + 300)).with_easing(move |t| {
                    let local = ((t * total_ms - delay_ms as f32) / 300.0).clamp(0.0, 1.0);
                    ease(local)
                });
            div()
                .relative()
                .w_full()
                .child(probe)
                .child(inner)
                .with_animation(
                    (
                        ElementId::Name(format!("SettingsReveal-{idx}").into()),
                        "reveal",
                    ),
                    reveal,
                    |el, t| el.top(px((1.0 - t) * 8.0)),
                )
        };

        let scroll_h = (f32::from(window.viewport_size().height) - 148.0).max(360.0);
        let content_col = div()
            .id("SettingsScrollArea")
            .flex_1()
            .min_w_0()
            .max_w(px(SETTINGS_CONTENT_WIDTH))
            .h(px(scroll_h))
            .track_scroll(&self.scroll_handle)
            .overflow_y_scroll()
            .child(
                div()
                    .relative()
                    .w_full()
                    .flex()
                    .flex_col()
                    .gap(px(space::MD))
                    .pb(px(space::XL))
                    .child(origin_probe)
                    .when_some(ro_notice, |d, n| d.child(n))
                    .child(parser_card)
                    .child(wrap_section(SettingsSection::Update, update_section))
                    .child(wrap_section(
                        SettingsSection::Appearance,
                        appearance_section,
                    ))
                    .child(wrap_section(SettingsSection::Tools, tools_section))
                    .child(wrap_section(SettingsSection::Workspace, workspace_section))
                    .child(wrap_section(SettingsSection::Backup, backup_section))
                    .child(wrap_section(SettingsSection::AiAccess, ai_section))
                    .child(wrap_section(SettingsSection::About, about_section)),
            );

        let parser_modal = self.parser_account_modal.clone();
        div()
            .id("SettingsPage")
            .test_support()
            .accessibility_id("SettingsPage")
            .relative()
            .w_full()
            .min_h_full()
            .child(
                PageScaffold::new("设置")
                    .subtitle("应用更新、外观主题、外部工具与工作区偏好")
                    .insets(layout::SETTINGS_INSETS)
                    .body(move |_| {
                        div()
                            .w_full()
                            .flex()
                            .flex_row()
                            .items_start()
                            .gap(px(space::LG))
                            .when_some(jump_rail, |d, r| d.child(r))
                            .child(content_col)
                    }),
            )
            .child(parser_modal)
    }
}
