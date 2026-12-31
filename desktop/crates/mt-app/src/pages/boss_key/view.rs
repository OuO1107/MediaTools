use crate::pages::PageId;
use crate::pages::boss_key::page::{BossKeyPage, PickerSortMode};
use gpui_kit::{
    Context, FontWeight, InteractiveElement, IntoElement, KeyDownEvent, ParentElement as _, Render,
    StatefulInteractiveElement, Styled as _, Window, div, prelude::FluentBuilder as _, px,
};
use mt_ui::{
    ActiveTokens as _, Badge, BadgeTone, Button, Card, Checkbox, EmptyState, Icon, IconButton,
    InlineNotice, PageScaffold, ScrollableElement as _, Segmented, SettingRow, Switch, TextField,
    WidthClass, font_size, radius, space,
};

impl Render for BossKeyPage {
    fn render(&mut self, _window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let tokens = *cx.tokens();
        let running = self.is_agent_running();
        let hidden = self.status.hidden;

        let (status_label, status_tone) = match self.status.lifecycle.as_str() {
            "Hidden" => (
                format!("已隐身（{} 窗口）", self.status.hidden_count),
                BadgeTone::Warning,
            ),
            "Running" => ("后台守护运行中".to_string(), BadgeTone::Success),
            "Starting" | "启动中" => ("正在启动守护…".to_string(), BadgeTone::Accent),
            "Error" => ("守护异常".to_string(), BadgeTone::Error),
            _ => ("未启动".to_string(), BadgeTone::Neutral),
        };

        let header_actions = div()
            .flex()
            .flex_row()
            .flex_wrap()
            .items_center()
            .gap(px(space::SM))
            .child(
                div()
                    .id("BossKeyHeaderStatusPill")
                    .child(Badge::new(status_label, status_tone)),
            )
            .when(running, |d| {
                d.child(
                    Button::new(
                        "BossKeyToggleButton",
                        if hidden {
                            "立即恢复"
                        } else {
                            "测试隐身"
                        },
                    )
                    .secondary()
                    .icon(Icon::Zap)
                    .disabled(self.is_busy)
                    .on_click(cx.listener(|this, _, window, cx| {
                        this.send_agent_action("toggle", "切换隐身", window, cx);
                    })),
                )
                .child(
                    Button::new("BossKeyRestoreButton", "全部恢复")
                        .compact()
                        .disabled(self.is_busy)
                        .on_click(cx.listener(|this, _, window, cx| {
                            this.send_agent_action("restore", "恢复窗口", window, cx);
                        })),
                )
                .child(
                    Button::new("BossKeyApplyButton", "同步热键与名单")
                        .compact()
                        .disabled(self.is_busy)
                        .on_click(cx.listener(|this, _, window, cx| {
                            this.send_agent_action("configure", "同步配置", window, cx);
                        })),
                )
                .child(
                    Button::new("BossKeyStopButton", "停止守护")
                        .danger()
                        .icon(Icon::Power)
                        .disabled(self.is_busy)
                        .on_click(cx.listener(|this, _, window, cx| this.stop_agent(window, cx))),
                )
            })
            .when(!running, |d| {
                d.child(
                    Button::new("BossKeyStartButton", "启动老板键守护")
                        .cta()
                        .icon(Icon::Shield)
                        .busy(self.is_busy)
                        .on_click(cx.listener(|this, _, window, cx| this.start_agent(window, cx))),
                )
            });

        // 3D 键帽热键录制卡 + 微缩桌面状态舞台
        let caps = self.prefs.chord().display_caps();
        let mut keycap_row = div()
            .flex()
            .flex_row()
            .flex_wrap()
            .items_center()
            .gap(px(8.0));
        for (idx, (label, is_accent)) in caps.into_iter().enumerate() {
            if idx > 0 {
                keycap_row = keycap_row.child(
                    div()
                        .text_size(px(font_size::BODY))
                        .text_color(tokens.text.tertiary)
                        .child("+"),
                );
            }
            let face_bg = if is_accent {
                tokens.keycap.accent_top
            } else {
                tokens.keycap.top
            };
            let side_bg = if is_accent {
                tokens.keycap.accent_side
            } else {
                tokens.keycap.side
            };
            let fg = if is_accent {
                tokens.text.on_accent
            } else {
                tokens.text.primary
            };
            keycap_row = keycap_row.child(
                div()
                    .pb(px(3.0))
                    .rounded(px(radius::INNER))
                    .bg(side_bg)
                    .child(
                        div()
                            .min_w(px(46.0))
                            .h(px(38.0))
                            .px(px(14.0))
                            .rounded(px(radius::INNER))
                            .bg(face_bg)
                            .border_1()
                            .border_color(tokens.border.normal)
                            .flex()
                            .items_center()
                            .justify_center()
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_size(px(font_size::BODY))
                            .text_color(fg)
                            .child(label),
                    ),
            );
        }

        // 微缩桌面预览
        let mini_desktop = div()
            .w_full()
            .h(px(96.0))
            .p(px(10.0))
            .rounded(px(radius::CONTROL))
            .bg(tokens.surface.recessed)
            .border_1()
            .border_color(tokens.border.subtle)
            .flex()
            .flex_row()
            .items_center()
            .justify_between()
            .gap(px(space::SM))
            .child(
                div()
                    .flex()
                    .flex_col()
                    .gap(px(4.0))
                    .child(
                        div()
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_size(px(font_size::BODY))
                            .child(if hidden {
                                "桌面已进入隐身保护"
                            } else if running {
                                "守护待命 · 按热键瞬间隐藏目标窗口"
                            } else {
                                "守护未启动 · 点击右上角启动后台提权守护"
                            }),
                    )
                    .child(
                        div()
                            .text_size(px(font_size::CAPTION))
                            .text_color(tokens.text.tertiary)
                            .child(format!("已绑定 {} 个目标窗口", self.prefs.bindings.len())),
                    ),
            )
            .child(
                div()
                    .w(px(110.0))
                    .h(px(64.0))
                    .rounded(px(radius::CONTROL))
                    .bg(tokens.surface.card)
                    .border_1()
                    .border_color(if hidden {
                        tokens.status.warning_border
                    } else if running {
                        tokens.status.success_border
                    } else {
                        tokens.border.normal
                    })
                    .flex()
                    .items_center()
                    .justify_center()
                    .child(if hidden {
                        Icon::EyeOff.element(22.0)
                    } else {
                        Icon::Monitor.element(22.0)
                    }),
            );

        let hotkey_card = Card::new().child(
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
                                .child("全局老板键热键"),
                        )
                        .child(
                            Button::new(
                                "BossKeyRecordButton",
                                if self.recording_hotkey {
                                    "请按下组合键（Esc 取消）…"
                                } else {
                                    "录制新热键"
                                },
                            )
                            .secondary()
                            .icon(Icon::BossKey)
                            .on_click(cx.listener(
                                |this, _, window, cx| {
                                    this.start_recording_hotkey(window, cx);
                                },
                            )),
                        ),
                )
                .child(keycap_row)
                .child(mini_desktop),
        );

        // 目标绑定窗口卡片
        let mut bound_list = div()
            .id("BossKeyBoundWindowsList")
            .max_h(px(280.0))
            .overflow_y_scrollbar()
            .flex()
            .flex_col()
            .gap(px(6.0));

        if self.prefs.bindings.is_empty() {
            bound_list = bound_list.child(EmptyState::new(
                Icon::Monitor,
                "尚未绑定任何隐藏目标窗口",
                "点击「从运行窗口选择」或「3 秒捕获前台窗口」加入老板键名单",
            ));
        } else {
            for (idx, b) in self.prefs.bindings.iter().enumerate() {
                let id_rm = b.id.clone();
                let proc_name = b.process_name();
                bound_list = bound_list.child(
                    div()
                        .id(("boss-bind", idx))
                        .px(px(10.0))
                        .py(px(8.0))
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
                                .flex()
                                .flex_col()
                                .gap(px(2.0))
                                .child(
                                    div()
                                        .truncate()
                                        .text_size(px(font_size::BODY))
                                        .child(b.title.clone()),
                                )
                                .child(
                                    div()
                                        .truncate()
                                        .text_size(px(font_size::CAPTION))
                                        .text_color(tokens.text.tertiary)
                                        .child(format!("{proc_name} · {}", b.class_name)),
                                ),
                        )
                        .child(
                            IconButton::new(
                                format!("BossKeyRemove-{idx}"),
                                Icon::Trash,
                                "移除绑定",
                            )
                            .ghost()
                            .on_click(cx.listener(
                                move |this, _, _, cx| {
                                    this.remove_binding(&id_rm, cx);
                                },
                            )),
                        ),
                );
            }
        }

        let capture_label = match self.countdown_seconds {
            Some(s) => format!("请切换目标窗口 ({s}s)…"),
            None => "3 秒捕获前台窗口".to_string(),
        };

        let bindings_card = Card::new().child(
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
                                .child(format!("目标窗口名单（{}）", self.prefs.bindings.len())),
                        )
                        .child(
                            div()
                                .flex()
                                .flex_row()
                                .flex_wrap()
                                .gap(px(space::SM))
                                .child(
                                    Button::new("BossKeyChooseWindowButton", "从运行窗口选择")
                                        .secondary()
                                        .icon(Icon::List)
                                        .on_click(cx.listener(|this, _, _, cx| {
                                            this.open_window_picker(cx);
                                        })),
                                )
                                .child(
                                    Button::new("BossKeyBindForegroundButton", capture_label)
                                        .compact()
                                        .icon(Icon::Crosshair)
                                        .disabled(self.countdown_seconds.is_some())
                                        .on_click(cx.listener(|this, _, window, cx| {
                                            this.start_foreground_capture(window, cx);
                                        })),
                                ),
                        ),
                )
                .child(bound_list),
        );

        // 场景预设管理 + 保护行为开关
        let mut preset_chips = div().flex().flex_row().flex_wrap().gap(px(6.0));
        for (idx, p) in self.prefs.presets.iter().enumerate() {
            let pid = p.id.clone();
            let active = self.active_preset_id.as_deref() == Some(p.id.as_str());
            preset_chips = preset_chips.child(
                div()
                    .id(("boss-preset", idx))
                    .px(px(10.0))
                    .py(px(5.0))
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
                    .text_size(px(font_size::CAPTION))
                    .child(format!("{} ({})", p.name, p.target_windows.len()))
                    .on_click(cx.listener(move |this, _, window, cx| {
                        this.apply_preset(&pid, window, cx);
                    })),
            );
        }

        let presets_and_opts = div()
            .flex()
            .flex_col()
            .gap(px(space::MD))
            .child(
                Card::new().child(
                    div()
                        .flex()
                        .flex_col()
                        .gap(px(space::SM))
                        .child(
                            div()
                                .text_size(px(font_size::CARD_TITLE))
                                .font_weight(FontWeight::SEMIBOLD)
                                .child("场景预设"),
                        )
                        .when(!self.prefs.presets.is_empty(), |d| d.child(preset_chips))
                        .child(
                            div()
                                .flex()
                                .flex_row()
                                .flex_wrap()
                                .items_center()
                                .gap(px(space::SM))
                                .child(div().flex_1().min_w(px(160.0)).child(TextField::new(
                                    "BossKeyPresetNameBox",
                                    &self.preset_name_input,
                                )))
                                .child(
                                    Button::new("BossKeySavePresetButton", "存为预设")
                                        .compact()
                                        .icon(Icon::Save)
                                        .on_click(cx.listener(|this, _, _, cx| {
                                            this.save_preset(cx);
                                        })),
                                )
                                .when(self.active_preset_id.is_some(), |d| {
                                    d.child(
                                        Button::new("BossKeyRenamePresetButton", "重命名")
                                            .compact()
                                            .on_click(cx.listener(|this, _, _, cx| {
                                                this.rename_active_preset(cx);
                                            })),
                                    )
                                    .child(
                                        Button::new("BossKeyDeletePresetButton", "删除")
                                            .danger()
                                            .on_click(cx.listener(|this, _, _, cx| {
                                                this.delete_active_preset(cx);
                                            })),
                                    )
                                }),
                        ),
                ),
            )
            .child(
                Card::new().child(
                    div()
                        .flex()
                        .flex_col()
                        .gap(px(4.0))
                        .child(
                            div()
                                .pb(px(4.0))
                                .text_size(px(font_size::CARD_TITLE))
                                .font_weight(FontWeight::SEMIBOLD)
                                .child("保护行为"),
                        )
                        .child(
                            SettingRow::new(
                                "BossKeyMatchProcessRow",
                                "按进程名宽容匹配",
                                Switch::new(
                                    "BossKeyMatchProcessSwitch",
                                    self.prefs.options.match_by_process_name,
                                    "",
                                )
                                .on_change(cx.listener(
                                    |this, v: &bool, _, cx| {
                                        this.prefs.options.match_by_process_name = *v;
                                        this.save_prefs(cx);
                                        cx.notify();
                                    },
                                )),
                            )
                            .note("目标应用重启后句柄变化时仍按同进程自动匹配隐藏"),
                        )
                        .child(
                            SettingRow::new(
                                "BossKeyPauseAudioRow",
                                "隐身时静音目标窗口音频",
                                Switch::new(
                                    "BossKeyPauseAudioSwitch",
                                    self.prefs.options.pause_media,
                                    "",
                                )
                                .on_change(cx.listener(
                                    |this, v: &bool, _, cx| {
                                        this.prefs.options.pause_media = *v;
                                        this.save_prefs(cx);
                                        cx.notify();
                                    },
                                )),
                            )
                            .note("隐藏窗口时同步静音，恢复窗口后自动还原音量"),
                        )
                        .child(
                            SettingRow::new(
                                "BossKeyRestoreOnExitRow",
                                "退出时自动恢复所有窗口",
                                Switch::new(
                                    "BossKeyRestoreOnExitSwitch",
                                    self.prefs.options.restore_on_exit,
                                    "",
                                )
                                .on_change(cx.listener(
                                    |this, v: &bool, _, cx| {
                                        this.prefs.options.restore_on_exit = *v;
                                        this.save_prefs(cx);
                                        cx.notify();
                                    },
                                )),
                            )
                            .note("防止守护进程退出后窗口永久留在后台不可见"),
                        )
                        .child(
                            SettingRow::new(
                                "BossKeyHideSelfRow",
                                "同时隐藏 MediaTools 主窗口",
                                Switch::new(
                                    "BossKeyHideSelfSwitch",
                                    self.prefs.options.hide_self,
                                    "",
                                )
                                .on_change(cx.listener(
                                    |this, v: &bool, _, cx| {
                                        this.prefs.options.hide_self = *v;
                                        this.save_prefs(cx);
                                        cx.notify();
                                    },
                                )),
                            )
                            .note("触发老板键时把 MediaTools 一并收进后台"),
                        )
                        .child(
                            SettingRow::new(
                                "BossKeyHideTrayRow",
                                "同时隐藏系统托盘图标",
                                Switch::new(
                                    "BossKeyHideTraySwitch",
                                    self.prefs.options.hide_tray,
                                    "",
                                )
                                .on_change(cx.listener(
                                    |this, v: &bool, _, cx| {
                                        this.prefs.options.hide_tray = *v;
                                        this.save_prefs(cx);
                                        cx.notify();
                                    },
                                )),
                            )
                            .note("隐身期间连托盘图标一起隐藏，按热键可照常恢复"),
                        ),
                ),
            );

        // 窗口选择器浮层卡片（展开在页面内，避免阻塞模态）
        let picker_card = if self.picker_open {
            let candidates = self.filtered_picker_windows();
            let sort_idx = match self.picker_sort {
                PickerSortMode::SelectedFirst => 0,
                PickerSortMode::ProcessName => 1,
            };
            let mut list_col = div()
                .id("BossKeyWindowPickerList")
                .max_h(px(260.0))
                .overflow_y_scrollbar()
                .flex()
                .flex_col()
                .gap(px(4.0));

            for (idx, (win, is_sel)) in candidates.into_iter().take(120).enumerate() {
                let item_click = win.clone();
                let label = format!("{} — {}", win.process_name(), win.title);
                list_col = list_col.child(
                    div()
                        .id(("boss-pick", idx))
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
                        .child(
                            Checkbox::new(format!("boss-pick-chk-{idx}"), is_sel, label).on_change(
                                cx.listener(move |this, _, _, cx| {
                                    this.toggle_binding(item_click.clone(), cx);
                                }),
                            ),
                        ),
                );
            }

            Some(
                Card::new().child(
                    div()
                        .id("BossKeyWindowPickerDialog")
                        .flex()
                        .flex_col()
                        .gap(px(space::SM))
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
                                        .font_weight(FontWeight::SEMIBOLD)
                                        .text_size(px(font_size::CARD_TITLE))
                                        .child("选择当前运行的窗口"),
                                )
                                .child(
                                    div()
                                        .flex()
                                        .flex_row()
                                        .items_center()
                                        .gap(px(space::SM))
                                        .child(
                                            Segmented::new(
                                                "BossKeyPickerSortSegmented",
                                                ["已选置顶", "按进程名"],
                                                sort_idx,
                                            )
                                            .on_change(cx.listener(|this, idx: &usize, _, cx| {
                                                this.picker_sort = if *idx == 1 {
                                                    PickerSortMode::ProcessName
                                                } else {
                                                    PickerSortMode::SelectedFirst
                                                };
                                                cx.notify();
                                            })),
                                        )
                                        .child(
                                            Button::new("BossKeyPickerClose", "完成")
                                                .primary()
                                                .on_click(cx.listener(|this, _, _, cx| {
                                                    this.picker_open = false;
                                                    cx.notify();
                                                })),
                                        ),
                                ),
                        )
                        .child(TextField::new(
                            "BossKeyWindowSearchBox",
                            &self.picker_search_input,
                        ))
                        .child(list_col),
                ),
            )
        } else {
            None
        };

        let notice_el = self
            .status_notice
            .as_ref()
            .map(|(sev, title, msg)| InlineNotice::new(*sev, title.clone(), msg.clone()));

        let focus_handle = self.focus_handle.clone();
        div()
            .id("BossKeyPage")
            .track_focus(&focus_handle)
            .size_full()
            .overflow_y_scrollbar()
            .on_key_down(cx.listener(|this, ev: &KeyDownEvent, window, cx| {
                this.handle_key_down(ev, window, cx);
            }))
            .child(
                PageScaffold::new("老板键")
                    .subtitle("设置全局快捷键，一键隐藏或恢复指定窗口")
                    .insets(PageId::BossKey.insets())
                    .actions([header_actions.into_any_element()])
                    .body(move |width| {
                        let main_grid = if width == WidthClass::Wide {
                            div()
                                .flex()
                                .flex_row()
                                .items_start()
                                .gap(px(space::MD))
                                .child(
                                    div()
                                        .flex_basis(px(0.0))
                                        .flex_grow(1.2)
                                        .min_w_0()
                                        .flex()
                                        .flex_col()
                                        .gap(px(space::MD))
                                        .child(hotkey_card)
                                        .child(bindings_card),
                                )
                                .child(
                                    div()
                                        .flex_basis(px(0.0))
                                        .flex_grow(1.0)
                                        .min_w_0()
                                        .child(presets_and_opts),
                                )
                        } else {
                            div()
                                .flex()
                                .flex_col()
                                .gap(px(space::MD))
                                .child(hotkey_card)
                                .child(bindings_card)
                                .child(presets_and_opts)
                        };

                        div()
                            .flex()
                            .flex_col()
                            .gap(px(space::MD))
                            .when_some(notice_el, |d, n| d.child(n))
                            .when_some(picker_card, |d, p| d.child(p))
                            .child(main_grid)
                    }),
            )
    }
}
