use crate::pages::photo_layout::canvas::render_photo_canvas;
use crate::pages::photo_layout::page::PhotoLayoutPage;
use gpui_kit::base::animation::cubic_bezier;
use gpui_kit::{
    Animation, AnimationExt, AnyElement, Context, ElementId, FontWeight, InteractiveElement,
    IntoElement, KeyDownEvent, KeyUpEvent, ParentElement as _, Render, StatefulInteractiveElement,
    Styled as _, TestSupportExt as _, Window, div, prelude::FluentBuilder as _, px,
};
use mt_contract::photo_layout::LayoutMode;
use mt_services::MixedImportChoice;
use mt_ui::{
    ActiveTokens as _, Badge, BadgeTone, Button, CANVAS_BG_PRESETS, Card, ColorField, Disclosure,
    Icon, InlineNotice, NumberField, PageScaffold, ScrollableElement as _, Segmented, SettingRow,
    Slider, Switch, font_size, layout, radius, space,
};
use std::time::Duration;

impl Render for PhotoLayoutPage {
    fn render(&mut self, window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let tokens = *cx.tokens();
        let win_w = f32::from(window.viewport_size().width);
        let stack_inspector = win_w < 610.0;
        let has_photos = self.total_photo_count() > 0;
        let mode = self.active_mode();
        let is_grid = mode == LayoutMode::Grid;
        let is_png = self.export_settings.format == 1;
        let land_c = self.landscape.len();
        let port_c = self.portrait.len();

        let mode_btn = |id: &'static str,
                        label: &'static str,
                        target: LayoutMode,
                        icon: Icon,
                        cx: &mut Context<Self>| {
            let active = mode == target;
            let btn = Button::new(id, label).icon(icon).on_click(cx.listener(
                move |this, _, window, cx| {
                    this.set_mode(target, window, cx);
                },
            ));
            if active { btn.primary() } else { btn.compact() }
        };

        let toolbar = div()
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
                    .gap(px(6.0))
                    .child(mode_btn(
                        "PhotoLayoutModeHorizontal",
                        "横排",
                        LayoutMode::Horizontal,
                        Icon::Columns,
                        cx,
                    ))
                    .child(mode_btn(
                        "PhotoLayoutModeVertical",
                        "竖排",
                        LayoutMode::Vertical,
                        Icon::Rows,
                        cx,
                    ))
                    .child(mode_btn(
                        "PhotoLayoutModeGrid",
                        "宫格",
                        LayoutMode::Grid,
                        Icon::PhotoLayout,
                        cx,
                    ))
                    .child(mode_btn(
                        "PhotoLayoutModeJustified",
                        "等高",
                        LayoutMode::Justified,
                        Icon::LayoutDashboard,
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
                        Button::new("PhotoLayoutImportFiles", "导入照片")
                            .compact()
                            .icon(Icon::FilePlus)
                            .busy(self.is_importing)
                            .disabled(self.is_exporting)
                            .on_click(cx.listener(|this, _, window, cx| {
                                this.pick_photos(window, cx);
                            })),
                    )
                    .child(
                        Button::new("PhotoLayoutImportFolder", "导入目录")
                            .compact()
                            .icon(Icon::Folder)
                            .disabled(self.is_exporting)
                            .on_click(cx.listener(|this, _, window, cx| {
                                this.pick_folder(window, cx);
                            })),
                    )
                    .child(
                        Button::new("PhotoLayoutUndo", "撤销")
                            .compact()
                            .icon(Icon::Undo)
                            .disabled(self.undo_stack.is_empty())
                            .on_click(cx.listener(|this, _, window, cx| {
                                this.undo(window, cx);
                            })),
                    )
                    .child(
                        Button::new("PhotoLayoutRedo", "重做")
                            .compact()
                            .icon(Icon::Redo)
                            .disabled(self.redo_stack.is_empty())
                            .on_click(cx.listener(|this, _, window, cx| {
                                this.redo(window, cx);
                            })),
                    )
                    .child(
                        Button::new("PhotoLayoutClear", "清空")
                            .danger()
                            .icon(Icon::Trash)
                            .disabled(!has_photos || self.is_exporting)
                            .on_click(cx.listener(|this, _, window, cx| {
                                this.clear_all(window, cx);
                            })),
                    ),
            );

        let reveal_motion = !cx.reduce_motion();
        let status_notice: Option<AnyElement> =
            self.status_banner.as_ref().map(|(sev, title, msg)| {
                let notice = InlineNotice::new(*sev, title.clone(), msg.clone()).into_any_element();
                if reveal_motion {
                    div()
                        .relative()
                        .w_full()
                        .child(notice)
                        .with_animation(
                            ElementId::Name(
                                format!("PhotoLayoutStatusReveal-{}", self.reveal_gen).into(),
                            ),
                            Animation::new(Duration::from_millis(350))
                                .with_easing(cubic_bezier(0.16, 1.0, 0.3, 1.0)),
                            |el, t| el.opacity(t).top(px((1.0 - t) * 8.0)),
                        )
                        .into_any_element()
                } else {
                    notice
                }
            });

        let canvas_el = render_photo_canvas(self, cx);

        // 右侧预览/设置面板（宽 286px，<610px 堆叠至画布下方；空画布也保留预览面板）
        let inspector = {
            let group_ix = usize::from(self.showing_portrait);
            let bg_hex = if self.export_settings.background_color_hex.trim().is_empty() {
                CANVAS_BG_PRESETS[0].hex.to_string()
            } else {
                self.export_settings.background_color_hex.clone()
            };
            let (res_r, res_c) = self.resolved_grid;

            let card = Card::new()
                .child(
                    div()
                        .flex()
                        .flex_col()
                        .gap(px(12.0))
                        .child(
                            div()
                                .flex()
                                .flex_col()
                                .gap(px(3.0))
                                .child(
                                    div()
                                        .text_size(px(font_size::LABEL))
                                        .font_weight(FontWeight::SEMIBOLD)
                                        .text_color(tokens.text.primary)
                                        .child("拼接预览"),
                                )
                                .child(
                                    div()
                                        .text_size(px(font_size::CAPTION))
                                        .text_color(tokens.text.secondary)
                                        .child(format!("照片：{} 张", self.total_photo_count())),
                                )
                                .child(
                                    div()
                                        .text_size(px(font_size::CAPTION))
                                        .text_color(if has_photos {
                                            tokens.status.success
                                        } else {
                                            tokens.status.warning
                                        })
                                        .child(if has_photos {
                                            "尺寸检查：通过"
                                        } else {
                                            "尺寸检查：未通过"
                                        }),
                                )
                                .when(!has_photos, |d| {
                                    d.child(
                                        div()
                                            .text_size(px(font_size::CAPTION))
                                            .text_color(tokens.status.warning)
                                            .child("请先导入照片。"),
                                    )
                                }),
                        )
                        .when(land_c > 0 && port_c > 0, |d| {
                            d.child(
                                div()
                                    .flex()
                                    .flex_col()
                                    .gap(px(6.0))
                                    .child(
                                        div()
                                            .text_size(px(font_size::LABEL))
                                            .font_weight(FontWeight::SEMIBOLD)
                                            .text_color(tokens.text.secondary)
                                            .child("朝向分组（分别导出）"),
                                    )
                                    .child(
                                        Segmented::new(
                                            "PhotoLayoutGroupSwitch",
                                            [format!("横图 ({land_c})"), format!("竖图 ({port_c})")],
                                            group_ix,
                                        )
                                        .on_change(cx.listener(|this, ix: &usize, window, cx| {
                                            this.set_showing_portrait(*ix == 1, window, cx);
                                        })),
                                    ),
                            )
                        })
                        .child(
                            div()
                                .flex()
                                .flex_col()
                                .gap(px(4.0))
                                .child(
                                    div()
                                        .text_size(px(font_size::CAPTION))
                                        .text_color(tokens.text.tertiary)
                                        .child(format!("导入来源：{}", self.import_summary_text)),
                                )
                                .child(
                                    div()
                                        .flex()
                                        .flex_col()
                                        .gap(px(4.0))
                                        .child(
                                            div()
                                                .text_size(px(font_size::CAPTION))
                                                .text_color(tokens.text.tertiary)
                                                .child("导出目录"),
                                        )
                                        .child({
                                            let out_dir = self.export_settings.output_directory.trim();
                                            let is_empty = out_dir.is_empty();
                                            div()
                                                .id("PhotoLayoutOutputDir")
                                                .test_support()
                                                .accessibility_id("PhotoLayoutOutputDir")
                                                .w_full()
                                                .min_h(px(30.0))
                                                .px(px(10.0))
                                                .py(px(5.0))
                                                .rounded(px(radius::CONTROL))
                                                .bg(tokens.surface.recessed)
                                                .border_1()
                                                .border_color(tokens.border.normal)
                                                .flex()
                                                .items_center()
                                                .child(
                                                    div()
                                                        .w_full()
                                                        .whitespace_normal()
                                                        .text_size(px(font_size::COMPACT))
                                                        .line_height(px(18.0))
                                                        .text_color(if is_empty {
                                                            tokens.text.tertiary
                                                        } else {
                                                            tokens.text.primary
                                                        })
                                                        .child(if is_empty {
                                                            "默认源目录/拼版输出".to_string()
                                                        } else {
                                                            out_dir.to_string()
                                                        }),
                                                )
                                        })
                                        .child(
                                            div()
                                                .flex()
                                                .flex_row()
                                                .items_center()
                                                .gap(px(6.0))
                                                .child(
                                                    Button::new(
                                                        "PhotoLayoutChooseOutputDir",
                                                        "目录",
                                                    )
                                                    .compact()
                                                    .icon(Icon::Folder)
                                                    .on_click(cx.listener(
                                                        |this, _, window, cx| {
                                                            this.choose_output_dir(window, cx);
                                                        },
                                                    )),
                                                )
                                                .child(
                                                    Button::new(
                                                        "PhotoLayoutOpenOutputDir",
                                                        "打开",
                                                    )
                                                    .compact()
                                                    .icon(Icon::ExternalLink)
                                                    .on_click(cx.listener(|this, _, _, cx| {
                                                        this.open_output_dir(cx);
                                                    })),
                                                )
                                                .child(
                                                    Button::new(
                                                        "PhotoLayoutResetOutputDir",
                                                        "重置",
                                                    )
                                                    .compact()
                                                    .icon(Icon::RotateCcw)
                                                    .on_click(cx.listener(|this, _, _, cx| {
                                                        this.reset_output_dir(cx);
                                                    })),
                                                ),
                                        ),
                                ),
                        )
                        .child(
                            div()
                                .flex()
                                .flex_col()
                                .gap(px(8.0))
                                .child(
                                    div()
                                        .text_size(px(font_size::LABEL))
                                        .font_weight(FontWeight::SEMIBOLD)
                                        .text_color(tokens.text.secondary)
                                        .child("排版参数"),
                                )
                                .child(
                                    div()
                                        .flex()
                                        .flex_row()
                                        .items_center()
                                        .justify_between()
                                        .gap(px(8.0))
                                        .child(
                                            div()
                                                .text_size(px(font_size::COMPACT))
                                                .text_color(tokens.text.secondary)
                                                .child("图片间距"),
                                        )
                                        .child(
                                            div().w(px(140.0)).child(
                                                NumberField::new(
                                                    "PhotoLayoutGap",
                                                    self.layout.gap as f64,
                                                    0.0,
                                                    200.0,
                                                    4.0,
                                                )
                                                .unit("px")
                                                .on_change(cx.listener(
                                                    |this, v: &f64, window, cx| {
                                                        this.set_gap(v.round() as i32, window, cx);
                                                    },
                                                )),
                                            ),
                                        ),
                                )
                                .when(is_grid, |d| {
                                    d.child(
                                        div()
                                            .flex()
                                            .flex_row()
                                            .items_center()
                                            .justify_between()
                                            .gap(px(8.0))
                                            .child(
                                                div()
                                                    .text_size(px(font_size::COMPACT))
                                                    .text_color(tokens.text.secondary)
                                                    .child("宫格行数"),
                                            )
                                            .child(
                                                div().w(px(140.0)).child(
                                                    NumberField::new(
                                                        "PhotoLayoutGridRows",
                                                        self.layout.rows as f64,
                                                        0.0,
                                                        50.0,
                                                        1.0,
                                                    )
                                                    .zero_label("自动")
                                                    .on_change(cx.listener(
                                                        |this, v: &f64, window, cx| {
                                                            this.set_grid_rows_or_cols(
                                                                true,
                                                                v.round() as i32,
                                                                window,
                                                                cx,
                                                            );
                                                        },
                                                    )),
                                                ),
                                            ),
                                    )
                                    .child(
                                        div()
                                            .flex()
                                            .flex_row()
                                            .items_center()
                                            .justify_between()
                                            .gap(px(8.0))
                                            .child(
                                                div()
                                                    .text_size(px(font_size::COMPACT))
                                                    .text_color(tokens.text.secondary)
                                                    .child("宫格列数"),
                                            )
                                            .child(
                                                div().w(px(140.0)).child(
                                                    NumberField::new(
                                                        "PhotoLayoutGridCols",
                                                        self.layout.columns as f64,
                                                        0.0,
                                                        50.0,
                                                        1.0,
                                                    )
                                                    .zero_label("自动")
                                                    .on_change(cx.listener(
                                                        |this, v: &f64, window, cx| {
                                                            this.set_grid_rows_or_cols(
                                                                false,
                                                                v.round() as i32,
                                                                window,
                                                                cx,
                                                            );
                                                        },
                                                    )),
                                                ),
                                            ),
                                    )
                                    .child(
                                        div()
                                            .text_size(px(font_size::CAPTION))
                                            .text_color(tokens.text.tertiary)
                                            .child(format!(
                                                "当前网格：{res_r} 行 × {res_c} 列（双击格内图可缩放裁切）"
                                            )),
                                    )
                                }),
                        )
                        .child(
                            div()
                                .flex()
                                .flex_col()
                                .gap(px(8.0))
                                .child(
                                    div()
                                        .text_size(px(font_size::LABEL))
                                        .font_weight(FontWeight::SEMIBOLD)
                                        .text_color(tokens.text.secondary)
                                        .child("导出规格"),
                                )
                                .child(
                                    div()
                                        .flex()
                                        .flex_row()
                                        .items_center()
                                        .justify_between()
                                        .gap(px(8.0))
                                        .child(
                                            div()
                                                .text_size(px(font_size::COMPACT))
                                                .text_color(tokens.text.secondary)
                                                .child("输出宽度"),
                                        )
                                        .child(
                                            div().w(px(140.0)).child(
                                                NumberField::new(
                                                    "PhotoLayoutOutputWidth",
                                                    self.export_settings.output_width as f64,
                                                    600.0,
                                                    16000.0,
                                                    200.0,
                                                )
                                                .unit("px")
                                                .on_change(cx.listener(
                                                    |this, v: &f64, window, cx| {
                                                        this.set_output_width(
                                                            v.round() as i32,
                                                            window,
                                                            cx,
                                                        );
                                                    },
                                                )),
                                            ),
                                        ),
                                )
                                .child(
                                    Segmented::new(
                                        "PhotoLayoutFormatSwitch",
                                        ["JPG", "PNG"],
                                        usize::from(is_png),
                                    )
                                    .on_change(cx.listener(|this, ix: &usize, _, cx| {
                                        this.set_export_format(*ix as i32, cx);
                                    })),
                                )
                                .when(is_png, |d| {
                                    d.child(
                                        SettingRow::new(
                                            "PhotoLayoutTransparentRow",
                                            "透明背景",
                                            Switch::new(
                                                "PhotoLayoutTransparentBg",
                                                self.export_settings.transparent_background,
                                                "",
                                            )
                                            .on_change(cx.listener(|this, next: &bool, _, cx| {
                                                this.set_transparent_bg(*next, cx);
                                            })),
                                        )
                                        .keep_inline(true)
                                        .divider(false),
                                    )
                                })
                                .when(!(is_png && self.export_settings.transparent_background), |d| {
                                    d.child(
                                        ColorField::new(
                                            "PhotoLayoutBgColor",
                                            &self.bg_color_input,
                                            bg_hex,
                                        )
                                        .presets(&CANVAS_BG_PRESETS)
                                        .error(self.bg_color_error.clone())
                                        .on_pick_preset(cx.listener(
                                            |this, hex: &gpui_kit::SharedString, window, cx| {
                                                this.pick_bg_color_preset(hex.clone(), window, cx);
                                            },
                                        )),
                                    )
                                })
                                .child(
                                    div()
                                        .flex()
                                        .flex_row()
                                        .items_center()
                                        .justify_between()
                                        .gap(px(8.0))
                                        .child(
                                            div()
                                                .text_size(px(font_size::COMPACT))
                                                .text_color(tokens.text.secondary)
                                                .child("体积上限"),
                                        )
                                        .child(
                                            div().w(px(140.0)).child(
                                                NumberField::new(
                                                    "PhotoLayoutMaxMb",
                                                    self.export_settings.maximum_file_size_megabytes,
                                                    0.0,
                                                    100.0,
                                                    1.0,
                                                )
                                                .unit("MB")
                                                .zero_label("不限")
                                                .on_change(cx.listener(|this, v: &f64, _, cx| {
                                                    this.set_max_mb(*v, cx);
                                                })),
                                            ),
                                        ),
                                )
                                .child(
                                    div()
                                        .flex()
                                        .flex_row()
                                        .items_center()
                                        .justify_between()
                                        .gap(px(8.0))
                                        .child(
                                            div()
                                                .text_size(px(font_size::COMPACT))
                                                .text_color(tokens.text.secondary)
                                                .child("打印 PPI"),
                                        )
                                        .child(
                                            div().w(px(140.0)).child(
                                                NumberField::new(
                                                    "PhotoLayoutPpi",
                                                    self.export_settings.ppi as f64,
                                                    72.0,
                                                    600.0,
                                                    10.0,
                                                )
                                                .unit("PPI")
                                                .on_change(cx.listener(
                                                    |this, v: &f64, window, cx| {
                                                        this.set_ppi(v.round() as i32, window, cx);
                                                    },
                                                )),
                                            ),
                                        ),
                                )
                                .when(!self.print_hint_text.is_empty(), |d| {
                                    d.child(
                                        div()
                                            .text_size(px(font_size::CAPTION))
                                            .text_color(tokens.text.tertiary)
                                            .child(self.print_hint_text.clone()),
                                    )
                                }),
                        )
                        .child(
                            Disclosure::new(
                                "PhotoLayoutWatermarkDisclosure",
                                "画布图片水印",
                                self.watermark_open,
                            )
                            .on_toggle(cx.listener(|this, open: &bool, _, cx| {
                                this.watermark_open = *open;
                                cx.notify();
                            }))
                            .child(
                                div()
                                    .flex()
                                    .flex_col()
                                    .gap(px(4.0))
                                    .child({
                                        let wm_path = self.watermark.source_path.trim();
                                        let is_empty = wm_path.is_empty();
                                        div()
                                            .id("PhotoLayoutWatermarkSource")
                                            .test_support()
                                            .accessibility_id("PhotoLayoutWatermarkSource")
                                            .w_full()
                                            .min_h(px(30.0))
                                            .px(px(10.0))
                                            .py(px(5.0))
                                            .rounded(px(radius::CONTROL))
                                            .bg(tokens.surface.recessed)
                                            .border_1()
                                            .border_color(tokens.border.normal)
                                            .child(
                                                div()
                                                    .w_full()
                                                    .whitespace_normal()
                                                    .text_size(px(font_size::COMPACT))
                                                    .line_height(px(18.0))
                                                    .text_color(if is_empty {
                                                        tokens.text.tertiary
                                                    } else {
                                                        tokens.text.primary
                                                    })
                                                    .child(if is_empty {
                                                        "未选择水印 PNG/SVG 图片".to_string()
                                                    } else {
                                                        wm_path.to_string()
                                                    }),
                                            )
                                    })
                                    .child(
                                        div()
                                            .flex()
                                            .flex_row()
                                            .items_center()
                                            .gap(px(6.0))
                                            .child(
                                                Button::new("PhotoLayoutWatermarkPick", "选图")
                                                    .compact()
                                                    .icon(Icon::Folder)
                                                    .on_click(cx.listener(
                                                        |this, _, window, cx| {
                                                            this.pick_watermark_image(window, cx);
                                                        },
                                                    )),
                                            )
                                            .child(
                                                Button::new("PhotoLayoutWatermarkClear", "清除")
                                                    .compact()
                                                    .icon(Icon::RotateCcw)
                                                    .disabled(
                                                        self.watermark.source_path.trim().is_empty(),
                                                    )
                                                    .on_click(cx.listener(|this, _, _, cx| {
                                                        this.watermark.source_path.clear();
                                                        this.persist_watermark(cx);
                                                        cx.notify();
                                                    })),
                                            ),
                                    ),
                            )
                            .child(
                                Switch::new(
                                    "PhotoLayoutWatermarkTop",
                                    self.watermark.top_enabled,
                                    "顶部水印",
                                )
                                .on_change(cx.listener(|this, next: &bool, _, cx| {
                                    this.watermark.top_enabled = *next;
                                    this.persist_watermark(cx);
                                    cx.notify();
                                })),
                            )
                            .child(
                                Switch::new(
                                    "PhotoLayoutWatermarkBottom",
                                    self.watermark.bottom_enabled,
                                    "底部水印",
                                )
                                .on_change(cx.listener(|this, next: &bool, _, cx| {
                                    this.watermark.bottom_enabled = *next;
                                    this.persist_watermark(cx);
                                    cx.notify();
                                })),
                            )
                            .child(
                                Slider::new(
                                    "PhotoLayoutWatermarkWidth",
                                    self.watermark.width_percent,
                                    10.0,
                                    100.0,
                                )
                                .step(5.0)
                                .default_value(100.0)
                                .readout(format!("宽 {:.0}%", self.watermark.width_percent))
                                .disabled(
                                    !(self.watermark.top_enabled || self.watermark.bottom_enabled),
                                )
                                .on_change(cx.listener(|this, v: &f64, _, cx| {
                                    this.watermark.width_percent = v.clamp(10.0, 100.0);
                                    this.persist_watermark(cx);
                                    cx.notify();
                                })),
                            )
                            .child(
                                Slider::new(
                                    "PhotoLayoutWatermarkOpacity",
                                    self.watermark.opacity * 100.0,
                                    5.0,
                                    100.0,
                                )
                                .step(5.0)
                                .default_value(100.0)
                                .readout(format!("{:.0}%", self.watermark.opacity * 100.0))
                                .disabled(
                                    !(self.watermark.top_enabled || self.watermark.bottom_enabled),
                                )
                                .on_change(cx.listener(|this, v: &f64, _, cx| {
                                    this.watermark.opacity = (*v / 100.0).clamp(0.05, 1.0);
                                    this.persist_watermark(cx);
                                    cx.notify();
                                })),
                            ),
                        ),
                );

            let export_cta = Button::new(
                "PhotoLayoutExport",
                if self.is_exporting {
                    "取消导出"
                } else {
                    "导出拼版"
                },
            )
            .cta()
            .full_width()
            .disabled(!has_photos)
            .busy(self.is_exporting)
            .on_click(cx.listener(|this, _, window, cx| {
                this.start_export(window, cx);
            }));

            // M13：右侧预览面板/导出结果区 350ms Reveal（导入或导出完成时重放）。
            let card_el: AnyElement = if reveal_motion {
                div()
                    .relative()
                    .w_full()
                    .child(card)
                    .with_animation(
                        ElementId::Name(
                            format!("PhotoLayoutInspectorReveal-{}", self.reveal_gen).into(),
                        ),
                        Animation::new(Duration::from_millis(350))
                            .with_easing(cubic_bezier(0.16, 1.0, 0.3, 1.0)),
                        |el, t| el.opacity(t).top(px((1.0 - t) * 8.0)),
                    )
                    .into_any_element()
            } else {
                card.into_any_element()
            };

            if stack_inspector {
                div()
                    .w_full()
                    .flex()
                    .flex_col()
                    .gap(px(space::SM))
                    .child(card_el)
                    .child(export_cta)
                    .into_any_element()
            } else {
                div()
                    .w(px(286.0))
                    .h(px(580.0))
                    .flex_shrink_0()
                    .flex()
                    .flex_col()
                    .gap(px(space::SM))
                    .child(
                        div()
                            .flex_1()
                            .min_h_0()
                            .overflow_y_scrollbar()
                            .child(card_el),
                    )
                    .child(export_cta)
                    .into_any_element()
            }
        };

        let mixed_modal = self.pending_mixed_import.as_ref().map(|pending| {
            let lc = pending.landscape.len();
            let pc = pending.portrait.len();
            div()
                .id("PhotoLayoutMixedChoiceDialog")
                .test_support()
                .accessibility_id("PhotoLayoutMixedChoiceDialog")
                .absolute()
                .inset_0()
                .bg(tokens.surface.overlay)
                .flex()
                .items_center()
                .justify_center()
                .p(px(20.0))
                .occlude()
                .child(
                    div()
                        .w(px(420.0))
                        .p(px(20.0))
                        .rounded(px(radius::CARD))
                        .bg(tokens.surface.card)
                        .border_1()
                        .border_color(tokens.border.strong)
                        .flex()
                        .flex_col()
                        .gap(px(14.0))
                        .child(
                            div()
                                .text_size(px(font_size::CARD_TITLE))
                                .font_weight(FontWeight::SEMIBOLD)
                                .text_color(tokens.text.primary)
                                .child("检测到横图与竖图混合导入"),
                        )
                        .child(
                            div()
                                .text_size(px(font_size::BODY))
                                .text_color(tokens.text.secondary)
                                .child(format!(
                                    "本次包含 {lc} 张横图（含方图）和 {pc} 张竖图。请选择导入方式："
                                )),
                        )
                        .child(
                            div()
                                .flex()
                                .flex_row()
                                .flex_wrap()
                                .justify_end()
                                .gap(px(space::SM))
                                .child(
                                    Button::new("PhotoLayoutMixedCancel", "取消")
                                        .ghost()
                                        .on_click(cx.listener(|this, _, window, cx| {
                                            this.resolve_mixed_import(
                                                MixedImportChoice::Cancel,
                                                window,
                                                cx,
                                            );
                                        })),
                                )
                                .child(
                                    Button::new(
                                        "PhotoLayoutMixedLandscape",
                                        format!("仅横图 ({lc})"),
                                    )
                                    .secondary()
                                    .on_click(cx.listener(
                                        |this, _, window, cx| {
                                            this.resolve_mixed_import(
                                                MixedImportChoice::Landscape,
                                                window,
                                                cx,
                                            );
                                        },
                                    )),
                                )
                                .child(
                                    Button::new(
                                        "PhotoLayoutMixedPortrait",
                                        format!("仅竖图 ({pc})"),
                                    )
                                    .secondary()
                                    .on_click(cx.listener(
                                        |this, _, window, cx| {
                                            this.resolve_mixed_import(
                                                MixedImportChoice::Portrait,
                                                window,
                                                cx,
                                            );
                                        },
                                    )),
                                )
                                .child(
                                    Button::new("PhotoLayoutMixedBoth", "分组全部导入")
                                        .primary()
                                        .on_click(cx.listener(|this, _, window, cx| {
                                            this.resolve_mixed_import(
                                                MixedImportChoice::Both,
                                                window,
                                                cx,
                                            );
                                        })),
                                ),
                        ),
                )
        });

        let workspace_body = if stack_inspector {
            div()
                .flex()
                .flex_col()
                .gap(px(space::MD))
                .child(div().w_full().h(px(420.0)).child(canvas_el))
                .child(inspector)
        } else {
            div()
                .flex()
                .flex_row()
                .items_stretch()
                .gap(px(space::MD))
                .child(div().flex_1().min_w_0().h(px(580.0)).child(canvas_el))
                .child(inspector)
        };

        div()
            .id("PhotoLayoutPage")
            .track_focus(&self.focus_handle)
            .test_support()
            .accessibility_id("PhotoLayoutPage")
            .relative()
            .w_full()
            .on_key_down(cx.listener(|this, ev: &KeyDownEvent, window, cx| {
                if ev.keystroke.key == "space" && !this.space_held {
                    this.space_held = true;
                    cx.notify();
                } else if ev.keystroke.modifiers.control && ev.keystroke.key == "z" {
                    this.undo(window, cx);
                } else if ev.keystroke.modifiers.control && ev.keystroke.key == "y" {
                    this.redo(window, cx);
                }
            }))
            .on_key_up(cx.listener(|this, ev: &KeyUpEvent, _, cx| {
                if ev.keystroke.key == "space" && this.space_held {
                    this.space_held = false;
                    cx.notify();
                }
            }))
            .child(
                PageScaffold::new("照片拼版")
                    .subtitle("拖拽槽位重排 · 横竖自动分组 · 原子暂存导出")
                    .badge(Badge::new(
                        if has_photos {
                            format!("{} 张照片", self.total_photo_count())
                        } else {
                            "空画布".to_string()
                        },
                        if has_photos {
                            BadgeTone::Accent
                        } else {
                            BadgeTone::Neutral
                        },
                    ))
                    .insets(layout::PHOTOLAYOUT_INSETS)
                    .body(move |_| {
                        div()
                            .flex()
                            .flex_col()
                            .gap(px(space::MD))
                            .child(toolbar)
                            .when_some(status_notice, |d, n| d.child(n))
                            .child(workspace_body)
                    }),
            )
            .when_some(mixed_modal, |d, m| d.child(m))
    }
}
