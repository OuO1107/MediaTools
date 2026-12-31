use crate::pages::watermark::canvas::render_preview;
use crate::pages::watermark::page::{NameModalMode, WatermarkModal, WatermarkPage};
use gpui_kit::base::animation::cubic_bezier;
use gpui_kit::{
    Animation, AnimationExt, Context, CursorStyle, ElementId, ExternalPaths, FontWeight,
    ImageSource, InteractiveElement, IntoElement, ParentElement as _, Render, Role,
    StatefulInteractiveElement, Styled as _, StyledImage as _, TestSupportExt as _, Window, div,
    prelude::FluentBuilder as _, px,
};
use mt_contract::watermark::{LocalPlacementState, WatermarkPresetState};
use mt_ui::{
    ActiveTokens as _, Badge, BadgeTone, Button, Card, Checkbox, Disclosure, Icon, NumberField,
    PageScaffold, ProgressLine, Segmented, Slider, TextField, font_size, layout, radius, space,
};
use std::path::{Path, PathBuf};
use std::time::Duration;

const ANCHOR_LABELS: [&str; 9] = [
    "左上", "上中", "右上", "左中", "居中", "右中", "左下", "下中", "右下",
];

fn anchor_grid(
    page: &WatermarkPage,
    placement: &LocalPlacementState,
    cx: &mut Context<WatermarkPage>,
) -> impl IntoElement {
    let tokens = *cx.tokens();
    let disabled = page.is_exporting;
    let mut grid = div().flex().flex_col().gap(px(3.0));
    for row in 0..3 {
        let mut line = div().flex().flex_row().gap(px(3.0));
        for col in 0..3 {
            let idx = row * 3 + col;
            let selected = placement.anchor == idx;
            let id = format!("WatermarkAnchor{idx}");
            let mut cell = div()
                .id(ElementId::Name(id.clone().into()))
                .test_support()
                .role(Role::Button)
                .accessibility_id(id)
                .aria_label(ANCHOR_LABELS[idx as usize])
                .w(px(30.0))
                .h(px(28.0))
                .flex()
                .items_center()
                .justify_center()
                .rounded(px(6.0))
                .border_1()
                .border_color(if selected {
                    tokens.accent.base
                } else {
                    tokens.border.subtle
                })
                .bg(if selected {
                    tokens.accent.subtle
                } else {
                    tokens.surface.control
                })
                .text_size(px(font_size::CAPTION))
                .text_color(if selected {
                    tokens.accent.text
                } else {
                    tokens.text.tertiary
                })
                .child(if selected { "●" } else { "·" });
            if !disabled {
                cell = cell.cursor(CursorStyle::PointingHand).on_click(cx.listener(
                    move |this, _, _, cx| {
                        this.set_anchor(idx, cx);
                    },
                ));
            }
            line = line.child(cell);
        }
        grid = grid.child(line);
    }
    grid
}

fn slot_row(
    page: &WatermarkPage,
    portrait: bool,
    cx: &mut Context<WatermarkPage>,
) -> impl IntoElement {
    let tokens = *cx.tokens();
    let exporting = page.is_exporting;
    let (id, clear_id, title, label) = if portrait {
        (
            "WatermarkPortrait",
            "WatermarkClearPortrait",
            "竖版水印",
            page.active_preset()
                .map(|p| page.slot_label(p, true))
                .unwrap_or_else(|| "选择或拖入透明 PNG".to_string()),
        )
    } else {
        (
            "WatermarkLandscape",
            "WatermarkClearLandscape",
            "横版水印",
            page.active_preset()
                .map(|p| page.slot_label(p, false))
                .unwrap_or_else(|| "选择或拖入透明 PNG".to_string()),
        )
    };
    let has_preset = page.active_preset().is_some();
    let thumb_img = if page.active_direction_portrait == portrait {
        page.watermark_image.clone()
    } else {
        None
    };
    let load_thumb_path = if thumb_img.is_none() && has_preset {
        page.active_preset()
            .map(|p| page.slot_display_path(p, portrait))
            .unwrap_or_default()
    } else {
        String::new()
    };
    let thumb_exists = !load_thumb_path.is_empty() && Path::new(&load_thumb_path).is_file();

    let mut slot_btn = div()
        .id(ElementId::Name(format!("{id}-Slot").into()))
        .test_support()
        .role(Role::Button)
        .accessibility_id(id)
        .aria_label(title)
        .flex_1()
        .min_w(px(0.0))
        .flex()
        .flex_row()
        .items_center()
        .gap(px(8.0))
        .px(px(6.0))
        .py(px(4.0))
        .rounded(px(radius::TAG))
        .bg(tokens.surface.control)
        .border_1()
        .border_color(tokens.border.subtle);

    if !exporting && has_preset {
        slot_btn = slot_btn
            .cursor(CursorStyle::PointingHand)
            .on_click(cx.listener(move |this, _, window, cx| {
                this.pick_watermark_png(portrait, window, cx);
            }))
            .drag_over::<ExternalPaths>(move |s, _, _, _| {
                s.border_color(tokens.accent.base).bg(tokens.accent.subtle)
            })
            .on_drop(cx.listener(move |this, paths: &ExternalPaths, window, cx| {
                let list: Vec<PathBuf> = paths.paths().to_vec();
                this.handle_slot_drop(list, portrait, window, cx);
            }));
    }

    let has_thumb = thumb_img.is_some();
    let thumb = div()
        .h(px(38.0))
        .w(px(54.0))
        .flex_none()
        .rounded(px(radius::TAG))
        .overflow_hidden()
        .bg(tokens.darkroom.checker)
        .flex()
        .items_center()
        .justify_center()
        .when_some(thumb_img, |d, img| {
            d.child(
                gpui_kit::img(ImageSource::Render(img))
                    .size_full()
                    .object_fit(gpui_kit::ObjectFit::Contain),
            )
        })
        .when(!has_thumb, |d| {
            d.child(Icon::Watermark.element(16.0).text_color(if thumb_exists {
                tokens.accent.text
            } else {
                tokens.text.tertiary
            }))
        });

    let label_el = div()
        .flex()
        .flex_col()
        .gap(px(2.0))
        .min_w(px(0.0))
        .child(
            div()
                .text_size(px(font_size::CAPTION))
                .font_weight(FontWeight::SEMIBOLD)
                .text_color(tokens.text.primary)
                .child(title),
        )
        .child(
            div()
                .text_size(px(font_size::META_SMALL))
                .text_color(tokens.text.secondary)
                .child(label),
        );

    let clear_disabled = exporting || !has_preset;
    div()
        .flex()
        .flex_row()
        .items_center()
        .gap(px(4.0))
        .child(slot_btn.child(thumb).child(label_el))
        .child(
            Button::new(clear_id, "")
                .ghost()
                .compact()
                .icon(Icon::Trash)
                .disabled(clear_disabled)
                .on_click(cx.listener(move |this, _, window, cx| {
                    this.clear_slot(portrait, window, cx);
                })),
        )
}

fn preset_header(
    page: &WatermarkPage,
    preset: Option<&WatermarkPresetState>,
    cx: &mut Context<WatermarkPage>,
) -> impl IntoElement {
    let tokens = *cx.tokens();
    let exporting = page.is_exporting;
    let presets = page.options.presets.clone();
    let active_name = preset
        .map(|p| p.name.clone())
        .unwrap_or_else(|| "选择预设".to_string());
    let both_ready = preset
        .map(|p| page.slot_ready(p, false) && page.slot_ready(p, true))
        .unwrap_or(false);

    let mut col = div().flex().flex_col().gap(px(6.0)).child(
        Button::new("WatermarkPresetSelect", active_name)
            .secondary()
            .full_width()
            .disabled(exporting || presets.is_empty())
            .on_click(cx.listener(|this, _, _, cx| {
                this.toggle_preset_dropdown(cx);
            })),
    );

    if page.preset_open {
        let mut list = div()
            .flex()
            .flex_col()
            .gap(px(2.0))
            .p(px(3.0))
            .rounded(px(radius::TAG))
            .bg(tokens.surface.inset)
            .border_1()
            .border_color(tokens.border.normal);
        for (i, p) in presets.iter().enumerate() {
            let selected = page.options.active_preset_id == p.id;
            let id = format!("WatermarkPresetOption-{i}");
            list = list.child(
                div()
                    .id(ElementId::Name(id.clone().into()))
                    .test_support()
                    .role(Role::Button)
                    .accessibility_id(id)
                    .aria_label(p.name.clone())
                    .px(px(8.0))
                    .py(px(5.0))
                    .rounded(px(5.0))
                    .bg(if selected {
                        tokens.accent.subtle
                    } else {
                        tokens.surface.control
                    })
                    .text_size(px(font_size::CAPTION))
                    .text_color(if selected {
                        tokens.accent.text
                    } else {
                        tokens.text.primary
                    })
                    .cursor(CursorStyle::PointingHand)
                    .child(p.name.clone())
                    .on_click(cx.listener(move |this, _, window, cx| {
                        this.select_preset(i, window, cx);
                    })),
            );
        }
        col = col.child(list);
    }

    col.child(
        div()
            .flex()
            .flex_row()
            .flex_wrap()
            .items_center()
            .gap(px(4.0))
            .child(
                Button::new("WatermarkNewPresetButton", "新建")
                    .compact()
                    .icon(Icon::Plus)
                    .disabled(exporting)
                    .on_click(cx.listener(|this, _, window, cx| {
                        this.open_new_preset_modal(window, cx);
                    })),
            )
            .child(
                Button::new("WatermarkSavePresetButton", "保存预设")
                    .primary()
                    .compact()
                    .icon(Icon::Save)
                    .disabled(exporting || !both_ready)
                    .on_click(cx.listener(|this, _, window, cx| {
                        this.save_active_preset(window, cx);
                    })),
            )
            .child(
                Button::new("WatermarkRenamePresetButton", "重命名")
                    .compact()
                    .icon(Icon::Pencil)
                    .disabled(exporting || preset.is_none())
                    .on_click(cx.listener(|this, _, window, cx| {
                        this.open_rename_preset_modal(window, cx);
                    })),
            )
            .child(
                Button::new("WatermarkDeletePresetButton", "删除")
                    .danger()
                    .compact()
                    .icon(Icon::Trash)
                    .disabled(exporting || preset.is_none())
                    .on_click(cx.listener(|this, _, _, cx| {
                        this.open_delete_preset_modal(cx);
                    })),
            ),
    )
}

fn output_settings(page: &WatermarkPage, cx: &mut Context<WatermarkPage>) -> impl IntoElement {
    let tokens = *cx.tokens();
    let exporting = page.is_exporting;
    let custom = page.options.use_custom_output_directory;
    let format = page.options.output_format.clamp(0, 2);
    let quality = page.options.jpeg_quality.clamp(1, 100);
    let folder_label = if page.options.custom_output_directory.trim().is_empty() {
        "选择输出文件夹".to_string()
    } else {
        page.options.custom_output_directory.clone()
    };

    let mut col = div().flex().flex_col().gap(px(9.0)).pt(px(6.0)).child(
        div()
            .flex()
            .flex_col()
            .gap(px(4.0))
            .child(
                div()
                    .text_size(px(font_size::CAPTION))
                    .text_color(tokens.text.secondary)
                    .child("导出位置"),
            )
            .child(
                Segmented::new(
                    "WatermarkDestinationSegmented",
                    ["原图目录\\水印", "自定义文件夹"],
                    usize::from(custom),
                )
                .disabled(exporting)
                .on_change(cx.listener(|this, ix: &usize, _, cx| {
                    this.set_output_custom(*ix == 1, cx);
                })),
            ),
    );

    if custom {
        col = col.child(
            Button::new("WatermarkOutputFolderButton", folder_label)
                .secondary()
                .compact()
                .full_width()
                .icon(Icon::Folder)
                .disabled(exporting)
                .on_click(cx.listener(|this, _, window, cx| {
                    this.pick_output_folder(window, cx);
                })),
        );
    }

    col = col.child(
        div()
            .flex()
            .flex_col()
            .gap(px(4.0))
            .child(
                div()
                    .text_size(px(font_size::CAPTION))
                    .text_color(tokens.text.secondary)
                    .child("输出格式"),
            )
            .child(
                Segmented::new(
                    "WatermarkFormatSegmented",
                    ["跟随原图", "统一 JPG", "统一 PNG"],
                    format as usize,
                )
                .disabled(exporting)
                .on_change(cx.listener(|this, ix: &usize, _, cx| {
                    this.set_output_format(*ix as i32, cx);
                })),
            ),
    );

    if format == 0 {
        col = col.child(
            div()
                .text_size(px(font_size::META_SMALL))
                .text_color(tokens.text.tertiary)
                .child("WebP、HEIC / HEIF 转为 PNG"),
        );
    }

    if format != 2 {
        col = col.child(
            div()
                .flex()
                .flex_col()
                .gap(px(4.0))
                .child(
                    div()
                        .text_size(px(font_size::CAPTION))
                        .text_color(tokens.text.secondary)
                        .child(format!("JPG 画质   {quality}%")),
                )
                .child(
                    Slider::new("WatermarkQualitySlider", quality as f64, 1.0, 100.0)
                        .step(1.0)
                        .default_value(95.0)
                        .readout(format!("{quality}%"))
                        .disabled(exporting)
                        .on_change(cx.listener(|this, v: &f64, _, cx| {
                            this.set_quality(*v, cx);
                        })),
                ),
        );
    }

    col = col
        .child(
            Checkbox::new(
                "WatermarkKeepMetadata",
                page.options.keep_metadata,
                "保留 EXIF / GPS（JPG、TIFF）",
            )
            .disabled(exporting)
            .on_change(cx.listener(|this, next: &bool, _, cx| {
                this.set_keep_metadata(*next, cx);
            })),
        )
        .child(
            Checkbox::new(
                "WatermarkAutoOpen",
                page.options.open_output_after_export,
                "完成后打开输出目录",
            )
            .disabled(exporting)
            .on_change(cx.listener(|this, next: &bool, _, cx| {
                this.set_open_after_export(*next, cx);
            })),
        );

    Disclosure::new(
        "WatermarkOutputSettings",
        "输出设置",
        page.output_settings_open,
    )
    .disabled(exporting)
    .on_toggle(cx.listener(|this, open: &bool, _, cx| {
        this.output_settings_open = *open;
        cx.notify();
    }))
    .child(col)
}

fn modal_overlay(
    page: &WatermarkPage,
    cx: &mut Context<WatermarkPage>,
) -> Option<gpui_kit::AnyElement> {
    let tokens = *cx.tokens();
    if page.modal == WatermarkModal::None {
        return None;
    }
    let mut card = div()
        .w(px(380.0))
        .max_w_full()
        .flex()
        .flex_col()
        .gap(px(12.0))
        .p(px(18.0))
        .rounded(px(radius::CARD))
        .bg(tokens.surface.card)
        .border_1()
        .border_color(tokens.border.strong);

    match &page.modal {
        WatermarkModal::None => return None,
        WatermarkModal::PresetName { mode, error } => {
            let (title, confirm_label) = match mode {
                NameModalMode::New => ("新建水印预设", "创建"),
                NameModalMode::Rename => ("重命名水印预设", "重命名"),
            };
            card = card
                .child(
                    div()
                        .text_size(px(font_size::CARD_TITLE))
                        .font_weight(FontWeight::SEMIBOLD)
                        .text_color(tokens.text.primary)
                        .child(title),
                )
                .child(
                    div()
                        .text_size(px(font_size::CAPTION))
                        .text_color(tokens.text.secondary)
                        .child("预设名称不能为空，且不能与已有预设重名。"),
                )
                .child(TextField::new("WatermarkNameInput", &page.name_input))
                .when_some(error.clone(), |d, err| {
                    d.child(
                        div()
                            .text_size(px(font_size::META_SMALL))
                            .text_color(tokens.status.error)
                            .child(err),
                    )
                })
                .child(
                    div()
                        .flex()
                        .flex_row()
                        .justify_end()
                        .gap(px(8.0))
                        .child(
                            Button::new("WatermarkNameCancelButton", "取消")
                                .secondary()
                                .on_click(cx.listener(|this, _, _, cx| {
                                    this.close_modal(cx);
                                })),
                        )
                        .child(
                            Button::new("WatermarkNameConfirmButton", confirm_label)
                                .primary()
                                .on_click(cx.listener(|this, _, window, cx| {
                                    this.confirm_name_modal(window, cx);
                                })),
                        ),
                );
        }
        WatermarkModal::DeletePreset => {
            let name = page
                .active_preset()
                .map(|p| p.name.clone())
                .unwrap_or_default();
            card = card
                .child(
                    div()
                        .text_size(px(font_size::CARD_TITLE))
                        .font_weight(FontWeight::SEMIBOLD)
                        .text_color(tokens.text.primary)
                        .child("删除水印预设"),
                )
                .child(
                    div()
                        .text_size(px(font_size::CAPTION))
                        .text_color(tokens.text.secondary)
                        .child(format!("删除「{name}」和缓存的水印副本？")),
                )
                .child(
                    div()
                        .flex()
                        .flex_row()
                        .justify_end()
                        .gap(px(8.0))
                        .child(
                            Button::new("WatermarkDeleteCancelButton", "取消")
                                .secondary()
                                .on_click(cx.listener(|this, _, _, cx| {
                                    this.close_modal(cx);
                                })),
                        )
                        .child(
                            Button::new("WatermarkDeleteConfirmButton", "删除")
                                .danger()
                                .on_click(cx.listener(|this, _, window, cx| {
                                    this.confirm_delete_preset(window, cx);
                                })),
                        ),
                );
        }
        WatermarkModal::PartialExport { ready, missing } => {
            card = card
                .child(
                    div()
                        .text_size(px(font_size::CARD_TITLE))
                        .font_weight(FontWeight::SEMIBOLD)
                        .text_color(tokens.text.primary)
                        .child("部分图片缺少水印"),
                )
                .child(
                    div()
                        .text_size(px(font_size::CAPTION))
                        .text_color(tokens.text.secondary)
                        .child(format!(
                            "{missing} 张图片缺少对应方向的水印。仅导出已就绪的 {ready} 张？"
                        )),
                )
                .child(
                    div()
                        .flex()
                        .flex_row()
                        .justify_end()
                        .gap(px(8.0))
                        .child(
                            Button::new("WatermarkPartialExportCancelButton", "先补齐水印")
                                .secondary()
                                .on_click(cx.listener(|this, _, _, cx| {
                                    this.close_modal(cx);
                                })),
                        )
                        .child(
                            Button::new("WatermarkPartialExportConfirmButton", "仅导出就绪项")
                                .primary()
                                .on_click(cx.listener(|this, _, window, cx| {
                                    this.confirm_partial_export(window, cx);
                                })),
                        ),
                );
        }
    }

    Some(
        div()
            .id("WatermarkModalOverlay")
            .test_support()
            .accessibility_id("WatermarkModalOverlay")
            .absolute()
            .inset_0()
            .occlude()
            .bg(tokens.surface.overlay)
            .flex()
            .items_center()
            .justify_center()
            .p(px(20.0))
            .child(card)
            .into_any_element(),
    )
}

impl Render for WatermarkPage {
    fn render(&mut self, window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let tokens = *cx.tokens();
        let win_w = f32::from(window.viewport_size().width);
        let narrow = win_w < 800.0;
        let exporting = self.is_exporting;
        let preset = self.active_preset().cloned();
        let queue_len = self.queue.len();
        let stats = self.stats_text();
        let feedback = self.feedback.clone();
        let progress = self.progress;
        let source_path = self
            .selected_index
            .and_then(|i| self.queue.get(i))
            .map(|i| i.source_path.clone())
            .unwrap_or_default();
        let export_path = self.selected_destination();
        let zoom_pct = (self.viewport.zoom * 100.0).round() as i32;

        let preview = render_preview(self, cx);

        // 左/中媒体区：预览舞台 + 工具条 + 路径 + 队列
        let media_toolbar = div()
            .flex()
            .flex_row()
            .flex_wrap()
            .items_center()
            .gap(px(6.0))
            .child(
                Button::new("WatermarkZoomButton", format!("{zoom_pct}%"))
                    .compact()
                    .icon(Icon::Maximize)
                    .disabled(exporting)
                    .on_click(cx.listener(|this, _, _, cx| {
                        this.reset_zoom(cx);
                    })),
            )
            .child(
                Button::new("WatermarkOriginalToggle", "原图")
                    .compact()
                    .icon(Icon::Eye)
                    .disabled(exporting)
                    .on_click(cx.listener(|this, _, _, cx| {
                        this.toggle_original(cx);
                    })),
            )
            .child(
                Button::new("WatermarkAddFilesButton", "选择图片")
                    .compact()
                    .icon(Icon::FilePlus)
                    .disabled(exporting)
                    .on_click(cx.listener(|this, _, window, cx| {
                        this.pick_images(window, cx);
                    })),
            )
            .child(
                Button::new("WatermarkAddFolderButton", "选择文件夹")
                    .compact()
                    .icon(Icon::Folder)
                    .disabled(exporting)
                    .on_click(cx.listener(|this, _, window, cx| {
                        this.pick_folder(window, cx);
                    })),
            );

        let paths_box = div()
            .flex()
            .flex_col()
            .gap(px(2.0))
            .px(px(8.0))
            .py(px(6.0))
            .max_h(px(112.0))
            .rounded(px(radius::TAG))
            .bg(tokens.surface.inset)
            .child(
                div()
                    .text_size(px(font_size::META_SMALL))
                    .text_color(tokens.text.tertiary)
                    .child(if source_path.is_empty() {
                        "图片来源：—".to_string()
                    } else {
                        format!("图片来源：{source_path}")
                    }),
            )
            .child(
                div()
                    .text_size(px(font_size::META_SMALL))
                    .text_color(tokens.text.tertiary)
                    .child(if export_path.is_empty() {
                        "导出到：—".to_string()
                    } else {
                        format!("导出到：{export_path}")
                    }),
            );

        let queue_rows = {
            let mut list = div()
                .id("WatermarkQueueList")
                .flex()
                .flex_col()
                .h(px(96.0))
                .overflow_y_scroll();
            for (idx, item) in self.queue.iter().enumerate() {
                let selected = self.selected_index == Some(idx);
                let name = Path::new(&item.source_path)
                    .file_name()
                    .and_then(|n| n.to_str())
                    .unwrap_or(&item.source_path)
                    .to_string();
                let dims = format!(
                    "{} × {} {}",
                    item.display_width,
                    item.display_height,
                    WatermarkPage::orientation_label(item)
                );
                let status = self.row_status(item, preset.as_ref());
                let status_color = if status.starts_with("缺") || status == "失败" {
                    tokens.status.warning
                } else if status == "已完成" {
                    tokens.status.success
                } else {
                    tokens.text.tertiary
                };
                let override_mode = item.override_mode.clamp(0, 3) as usize;
                // 所有队列行优先显示各自真实缩略图；缩略图尚未解码完成时，选中行先用大图预览兜底。
                let thumb_img = self.thumbnails.get(&item.source_path).cloned().or_else(|| {
                    if selected {
                        self.preview_image.clone()
                    } else {
                        None
                    }
                });
                let has_thumb = thumb_img.is_some();
                let row_id = format!("WatermarkQueueRow-{idx}");
                let mut row = div()
                    .id(ElementId::Name(format!("{row_id}-wrap").into()))
                    .test_support()
                    .role(Role::Button)
                    .accessibility_id(row_id)
                    .aria_label(name.clone())
                    .flex()
                    .flex_row()
                    .items_center()
                    .gap(px(8.0))
                    .h(px(48.0))
                    .px(px(8.0))
                    .rounded(px(radius::TAG))
                    .bg(if selected {
                        tokens.surface.hover
                    } else {
                        tokens.surface.card
                    })
                    .border_1()
                    .border_color(if selected {
                        tokens.accent.border
                    } else {
                        tokens.border.subtle
                    });
                if !exporting {
                    row = row.cursor(CursorStyle::PointingHand).on_click(cx.listener(
                        move |this, _, window, cx| {
                            this.select_row(idx, window, cx);
                        },
                    ));
                }
                row = row
                    .child(
                        div()
                            .size(px(36.0))
                            .flex_none()
                            .rounded(px(radius::TAG))
                            .overflow_hidden()
                            .bg(tokens.surface.inset)
                            .flex()
                            .items_center()
                            .justify_center()
                            .when_some(thumb_img, |d, img| {
                                d.child(
                                    gpui_kit::img(ImageSource::Render(img))
                                        .size_full()
                                        .object_fit(gpui_kit::ObjectFit::Cover),
                                )
                            })
                            .when(!has_thumb, |d| {
                                d.child(Icon::Image.element(16.0).text_color(tokens.text.tertiary))
                            }),
                    )
                    .child(
                        div()
                            .flex_1()
                            .min_w(px(0.0))
                            .flex()
                            .flex_col()
                            .gap(px(2.0))
                            .child(
                                div()
                                    .text_size(px(font_size::CAPTION))
                                    .text_color(tokens.text.primary)
                                    .child(name),
                            )
                            .child(
                                div()
                                    .text_size(px(font_size::META_SMALL))
                                    .text_color(tokens.text.tertiary)
                                    .child(dims),
                            ),
                    )
                    .child(
                        div()
                            .w(px(84.0))
                            .text_size(px(font_size::META_SMALL))
                            .text_color(status_color)
                            .child(status),
                    )
                    .child(
                        div().w(px(132.0)).child(
                            Segmented::new(
                                format!("WatermarkOverride-{idx}"),
                                ["自动", "横版", "竖版", "跳过"],
                                override_mode,
                            )
                            .disabled(exporting)
                            .on_change(cx.listener(
                                move |this, ix: &usize, window, cx| {
                                    this.set_override_mode(idx, *ix as i32, window, cx);
                                },
                            )),
                        ),
                    )
                    .child(
                        Button::new(format!("WatermarkRemoveRow-{idx}", idx = idx), "")
                            .ghost()
                            .compact()
                            .icon(Icon::Trash)
                            .disabled(exporting)
                            .on_click(cx.listener(move |this, _, window, cx| {
                                this.remove_row(idx, window, cx);
                            })),
                    );
                list = list.child(row);
            }
            list
        };

        let queue_card = Card::new().padding(10.0).child(
            div()
                .flex()
                .flex_col()
                .gap(px(6.0))
                .child(
                    div()
                        .text_size(px(font_size::LABEL))
                        .font_weight(FontWeight::SEMIBOLD)
                        .text_color(tokens.text.primary)
                        .child(format!("图片队列 {queue_len}")),
                )
                .when(queue_len == 0, |d| {
                    d.child(
                        div()
                            .text_size(px(font_size::CAPTION))
                            .text_color(tokens.text.tertiary)
                            .py(px(8.0))
                            .child("队列为空，添加图片后会显示在这里"),
                    )
                })
                .when(queue_len > 0, |d| d.child(queue_rows)),
        );

        let media_pane = div()
            .flex_1()
            .min_w(px(0.0))
            .flex()
            .flex_col()
            .gap(px(10.0))
            .child(div().h(px(420.0)).w_full().child(preview))
            .child(media_toolbar)
            .child(paths_box)
            .child(queue_card);

        // 右侧设置面板
        let mut settings_inner = div()
            .flex()
            .flex_col()
            .gap(px(9.0))
            .p(px(12.0))
            .child(preset_header(self, preset.as_ref(), cx));

        if let Some(p) = preset.as_ref() {
            let mode = p.overlay_mode.clamp(0, 1) as usize;
            let fit = p.full_frame_fit.clamp(0, 1) as usize;
            let opacity_pct = (p.opacity * 100.0).clamp(0.0, 100.0);

            settings_inner =
                settings_inner
                    .child(
                        div()
                            .flex()
                            .flex_col()
                            .gap(px(6.0))
                            .child(
                                div()
                                    .flex()
                                    .flex_col()
                                    .gap(px(4.0))
                                    .child(
                                        div()
                                            .text_size(px(font_size::CAPTION))
                                            .text_color(tokens.text.secondary)
                                            .child("叠加模式"),
                                    )
                                    .child(
                                        Segmented::new(
                                            "WatermarkModeSegmented",
                                            ["全画幅贴合", "局部小 Logo"],
                                            mode,
                                        )
                                        .disabled(exporting)
                                        .on_change(
                                            cx.listener(|this, ix: &usize, window, cx| {
                                                this.set_overlay_mode(*ix as i32, window, cx);
                                            }),
                                        ),
                                    ),
                            )
                            .when(mode == 0, |d| {
                                d.child(
                                    div()
                                        .flex()
                                        .flex_col()
                                        .gap(px(4.0))
                                        .child(
                                            div()
                                                .text_size(px(font_size::CAPTION))
                                                .text_color(tokens.text.secondary)
                                                .child("全画幅适配"),
                                        )
                                        .child(
                                            Segmented::new(
                                                "WatermarkFitSegmented",
                                                ["等比居中", "铺满裁切"],
                                                fit,
                                            )
                                            .disabled(exporting)
                                            .on_change(cx.listener(|this, ix: &usize, _, cx| {
                                                this.set_full_frame_fit(*ix as i32, cx);
                                            })),
                                        ),
                                )
                            })
                            .when(mode == 1, |d| {
                                d.child(
                                    div()
                                        .flex()
                                        .flex_col()
                                        .gap(px(4.0))
                                        .child(
                                            div()
                                                .text_size(px(font_size::CAPTION))
                                                .text_color(tokens.text.secondary)
                                                .child("调节方向"),
                                        )
                                        .child(
                                            Segmented::new(
                                                "WatermarkDirectionSegmented",
                                                ["调节横版", "调节竖版"],
                                                usize::from(self.active_direction_portrait),
                                            )
                                            .disabled(exporting)
                                            .on_change(cx.listener(
                                                |this, ix: &usize, window, cx| {
                                                    this.set_active_direction(*ix == 1, window, cx);
                                                },
                                            )),
                                        ),
                                )
                            }),
                    )
                    .child(
                        div()
                            .flex()
                            .flex_col()
                            .gap(px(4.0))
                            .child(
                                div()
                                    .text_size(px(font_size::CAPTION))
                                    .text_color(tokens.text.secondary)
                                    .child(format!("不透明度   {opacity_pct:.0}%")),
                            )
                            .child(
                                Slider::new("WatermarkOpacitySlider", opacity_pct, 0.0, 100.0)
                                    .step(1.0)
                                    .default_value(100.0)
                                    .readout(format!("{opacity_pct:.0}%"))
                                    .disabled(exporting)
                                    .on_change(cx.listener(|this, v: &f64, _, cx| {
                                        this.set_opacity_percent(*v, cx);
                                    })),
                            ),
                    )
                    .child(slot_row(self, false, cx))
                    .child(slot_row(self, true, cx));

            if mode == 1 {
                let placement = if self.active_direction_portrait {
                    p.portrait_slot.local_placement.clone()
                } else {
                    p.landscape_slot.local_placement.clone()
                };
                let scale = placement.scale_percent.clamp(1.0, 100.0);
                let margin = placement.margin_percent.clamp(0.0, 50.0);
                let ox = placement.offset_x_percent.clamp(-100.0, 100.0);
                let oy = placement.offset_y_percent.clamp(-100.0, 100.0);
                let local_panel = div()
                    .flex()
                    .flex_row()
                    .items_start()
                    .gap(px(10.0))
                    .child(anchor_grid(self, &placement, cx))
                    .child(
                        div()
                            .flex_1()
                            .min_w(px(0.0))
                            .flex()
                            .flex_col()
                            .gap(px(6.0))
                            .child(
                                div()
                                    .flex()
                                    .flex_col()
                                    .gap(px(2.0))
                                    .child(
                                        div()
                                            .text_size(px(font_size::CAPTION))
                                            .text_color(tokens.text.secondary)
                                            .child(format!("图宽占比   {scale:.0}%")),
                                    )
                                    .child(
                                        Slider::new("WatermarkScaleSlider", scale, 1.0, 100.0)
                                            .step(1.0)
                                            .default_value(20.0)
                                            .readout(format!("{scale:.0}%"))
                                            .disabled(exporting)
                                            .on_change(cx.listener(|this, v: &f64, _, cx| {
                                                this.set_scale_percent(*v, cx);
                                            })),
                                    ),
                            )
                            .child(
                                div()
                                    .flex()
                                    .flex_col()
                                    .gap(px(2.0))
                                    .child(
                                        div()
                                            .text_size(px(font_size::CAPTION))
                                            .text_color(tokens.text.secondary)
                                            .child(format!("边距   {margin:.0}%")),
                                    )
                                    .child(
                                        Slider::new("WatermarkMarginSlider", margin, 0.0, 50.0)
                                            .step(1.0)
                                            .default_value(3.0)
                                            .readout(format!("{margin:.0}%"))
                                            .disabled(exporting)
                                            .on_change(cx.listener(|this, v: &f64, _, cx| {
                                                this.set_margin_percent(*v, cx);
                                            })),
                                    ),
                            ),
                    );
                settings_inner = settings_inner.child(local_panel).child(
                    div()
                        .flex()
                        .flex_col()
                        .gap(px(6.0))
                        .child(
                            div()
                                .flex()
                                .flex_row()
                                .gap(px(6.0))
                                .child(
                                    div()
                                        .flex_1()
                                        .flex()
                                        .flex_col()
                                        .gap(px(2.0))
                                        .child(
                                            div()
                                                .text_size(px(font_size::META_SMALL))
                                                .text_color(tokens.text.secondary)
                                                .child("水平偏移 %"),
                                        )
                                        .child(
                                            NumberField::new(
                                                "WatermarkOffsetXField",
                                                ox,
                                                -100.0,
                                                100.0,
                                                0.1,
                                            )
                                            .precision(1)
                                            .unit("%")
                                            .disabled(exporting)
                                            .on_change(cx.listener(|this, v: &f64, _, cx| {
                                                this.set_offset_percent(true, *v, cx);
                                            })),
                                        ),
                                )
                                .child(
                                    div()
                                        .flex_1()
                                        .flex()
                                        .flex_col()
                                        .gap(px(2.0))
                                        .child(
                                            div()
                                                .text_size(px(font_size::META_SMALL))
                                                .text_color(tokens.text.secondary)
                                                .child("垂直偏移 %"),
                                        )
                                        .child(
                                            NumberField::new(
                                                "WatermarkOffsetYField",
                                                oy,
                                                -100.0,
                                                100.0,
                                                0.1,
                                            )
                                            .precision(1)
                                            .unit("%")
                                            .disabled(exporting)
                                            .on_change(cx.listener(|this, v: &f64, _, cx| {
                                                this.set_offset_percent(false, *v, cx);
                                            })),
                                        ),
                                ),
                        )
                        .child(
                            Button::new("WatermarkResetOffsetButton", "重置偏移")
                                .secondary()
                                .compact()
                                .icon(Icon::RotateCcw)
                                .disabled(exporting)
                                .on_click(cx.listener(|this, _, _, cx| {
                                    this.reset_offsets(cx);
                                })),
                        ),
                );
            }
        } else {
            settings_inner = settings_inner.child(
                div()
                    .text_size(px(font_size::CAPTION))
                    .text_color(tokens.text.tertiary)
                    .child("请先新建水印预设"),
            );
        }

        settings_inner = settings_inner.child(output_settings(self, cx));

        let bottom_stack = div()
            .flex()
            .flex_col()
            .gap(px(7.0))
            .px(px(14.0))
            .pt(px(6.0))
            .pb(px(12.0))
            .border_t_1()
            .border_color(tokens.border.subtle)
            .child(
                div()
                    .id("WatermarkFeedback")
                    .test_support()
                    .accessibility_id("WatermarkFeedback")
                    .text_size(px(font_size::CAPTION))
                    .text_color(tokens.text.secondary)
                    .child(if feedback.is_empty() {
                        "准备就绪".to_string()
                    } else {
                        feedback
                    }),
            )
            .when(exporting, |d| {
                d.child(
                    div()
                        .id("WatermarkProgress")
                        .test_support()
                        .accessibility_id("WatermarkProgress")
                        .child(ProgressLine::new("WatermarkProgressLine", progress)),
                )
            })
            .when(!exporting, |d| {
                d.child(
                    Button::new("WatermarkExportButton", "导出全部")
                        .cta()
                        .full_width()
                        .icon(Icon::Play)
                        .disabled(queue_len == 0 || exporting)
                        .on_click(cx.listener(|this, _, window, cx| {
                            this.start_export(window, cx);
                        })),
                )
            })
            .when(exporting, |d| {
                d.child(
                    Button::new("WatermarkCancelButton", "取消导出")
                        .danger()
                        .full_width()
                        .icon(Icon::Square)
                        .on_click(cx.listener(|this, _, _, cx| {
                            this.cancel_export(cx);
                        })),
                )
            });

        // M13：导出结果/反馈区每次导出结束后 300ms Reveal；系统开启减少动效时保持静态。
        let bottom_stack: gpui_kit::AnyElement = if cx.reduce_motion() {
            bottom_stack.into_any_element()
        } else {
            div()
                .relative()
                .w_full()
                .child(bottom_stack)
                .with_animation(
                    ElementId::Name(
                        format!("WatermarkResultReveal-{}", self.result_reveal_gen).into(),
                    ),
                    Animation::new(Duration::from_millis(300))
                        .with_easing(cubic_bezier(0.16, 1.0, 0.3, 1.0)),
                    |el, t| el.opacity(t).top(px((1.0 - t) * 8.0)),
                )
                .into_any_element()
        };

        let inspector_width = if narrow { None } else { Some(324.0) };
        let inspector_card = Card::new().padding(0.0).child(
            div()
                .flex()
                .flex_col()
                .w_full()
                .when_some(inspector_width, |d, w| d.w(px(w)))
                .child(
                    div()
                        .id("WatermarkInspectorScroll")
                        .flex()
                        .flex_col()
                        .max_h(px(540.0))
                        .overflow_y_scroll()
                        .child(settings_inner),
                )
                .child(bottom_stack),
        );

        let inspector = div()
            .flex_none()
            .when(narrow, |d| d.w_full())
            .when(!narrow, |d| d.w(px(324.0)))
            .child(inspector_card);

        let body = div()
            .flex()
            .when(narrow, |d| d.flex_col())
            .when(!narrow, |d| d.flex_row())
            .items_start()
            .gap(px(12.0))
            .child(media_pane)
            .child(inspector);

        let actions: Vec<gpui_kit::AnyElement> = vec![
            Button::new("WatermarkClearButton", "清空队列")
                .secondary()
                .compact()
                .icon(Icon::Trash)
                .disabled(queue_len == 0 || exporting)
                .on_click(cx.listener(|this, _, window, cx| {
                    this.clear_queue(window, cx);
                }))
                .into_any_element(),
            Button::new("WatermarkOpenOutputButton", "打开输出目录")
                .secondary()
                .compact()
                .icon(Icon::Folder)
                .disabled(exporting)
                .on_click(cx.listener(|this, _, _, cx| {
                    this.open_output_dir(cx);
                }))
                .into_any_element(),
        ];

        let modal = modal_overlay(self, cx);

        let page = PageScaffold::new("批量水印")
            .subtitle("透明 PNG 水印 · 横版 / 竖版分别匹配")
            .badge(Badge::new(
                {
                    let (l, p, m) = self.stats_counts();
                    let _ = (l, p);
                    if m > 0 {
                        format!("缺水印 {m} 张")
                    } else {
                        "就绪".to_string()
                    }
                },
                if self.stats_counts().2 > 0 {
                    BadgeTone::Neutral
                } else {
                    BadgeTone::Accent
                },
            ))
            .actions(actions)
            .insets(layout::WATERMARK_INSETS)
            .body(move |_| {
                div()
                    .flex()
                    .flex_col()
                    .gap(px(space::SM))
                    .child(
                        div()
                            .id("WatermarkStats")
                            .test_support()
                            .accessibility_id("WatermarkStats")
                            .text_size(px(font_size::CAPTION))
                            .text_color(tokens.text.secondary)
                            .child(stats),
                    )
                    .child(body)
            });

        div()
            .id("WatermarkPage")
            .track_focus(&self.focus_handle)
            .test_support()
            .accessibility_id("WatermarkPage")
            .relative()
            .w_full()
            .min_h_full()
            .child(page)
            .when_some(modal, |d, m| d.child(m))
    }
}
