use gpui_kit::{
    AppContext as _, Context, Entity, FontWeight, IntoElement, ParentElement as _, Render,
    SharedString, Styled as _, Window, div, px,
};
use mt_ui::{
    ACCENT_PRESETS, ActiveTokens as _, Badge, BadgeTone, Button, CanvasSurface, CanvasViewport,
    Card, Checkbox, ColorField, ConfirmSpec, DEFAULT_ACCENT_RGB, Disclosure, DropZone, EmptyState,
    Icon, IconButton, IndexPath, InlineNotice, InputEvent, InputState, MediaCompareMode,
    MediaFitMode, MediaGrid, MediaGridCard, MediaStage, NoticeSeverity, NumberField, PageScaffold,
    PathField, ProgressLine, QueueList, Scheme, ScrollableElement as _, SearchableVec, Segmented,
    Select, SelectState, SettingRow, Slider, Switch, SystemColors, TextField, Tokens, WidthClass,
    confirm, font_size, layout, rgb_hex, space,
};
use std::rc::Rc;

pub struct GalleryView {
    scheme: Scheme,
    clicks: usize,
    segment_ix: usize,
    switch_on: bool,
    switch_disabled: bool,
    check_on: bool,
    disclosure_open: bool,
    dialog_count: usize,
    input_normal: Entity<InputState>,
    input_error: Entity<InputState>,
    input_readonly: Entity<InputState>,
    input_disabled: Entity<InputState>,
    select_normal: Entity<SelectState<SearchableVec<SharedString>>>,
    select_empty: Entity<SelectState<SearchableVec<SharedString>>>,
    color_input: Entity<InputState>,
    color_hex: SharedString,
    number_val: f64,
    slider_val: f64,
    sample_path: SharedString,
    canvas_viewport: CanvasViewport,
    stage_split: f32,
    stage_mode: MediaCompareMode,
    grid_selected: usize,
    ime_text: SharedString,
    _sub: gpui_kit::Subscription,
    _color_sub: gpui_kit::Subscription,
}

impl GalleryView {
    pub fn new(initial_scheme: Scheme, window: &mut Window, cx: &mut Context<Self>) -> Self {
        let input_normal = cx.new(|cx| {
            InputState::new(window, cx).placeholder("在此测试中文输入法（微软拼音）或输入文本…")
        });
        let input_error = cx.new(|cx| {
            let mut s = InputState::new(window, cx).placeholder("错误态输入");
            s.set_value("无效路径 ::bad", window, cx);
            s
        });
        let input_readonly = cx.new(|cx| {
            let mut s = InputState::new(window, cx);
            s.set_value("C:\\Users\\Demo\\MediaTools\\settings.json", window, cx);
            s
        });
        let input_disabled = cx.new(|cx| {
            let mut s = InputState::new(window, cx);
            s.set_value("已禁用输入内容", window, cx);
            s
        });
        let select_normal = cx.new(|cx| {
            SelectState::new(
                SearchableVec::new(vec![
                    "FLAC · 无损".into(),
                    "WAV · 无损".into(),
                    "MP4 · 无损优先".into(),
                    "PNG · 无损".into(),
                ]),
                Some(IndexPath::default()),
                window,
                cx,
            )
        });
        let select_empty =
            cx.new(|cx| SelectState::new(SearchableVec::new(Vec::new()), None, window, cx));
        let initial_hex: SharedString = ACCENT_PRESETS[0].hex.into();
        let color_input = cx.new(|cx| {
            let mut s = InputState::new(window, cx);
            s.set_value(initial_hex.clone(), window, cx);
            s
        });

        let sub = cx.subscribe_in(&input_normal, window, |this, state, event, _, cx| {
            if matches!(event, InputEvent::Change) {
                let val = state.read(cx).value().to_string();
                eprintln!("gallery_ime_text={val:?}");
                this.ime_text = val.into();
                cx.notify();
            }
        });
        let color_sub = cx.subscribe_in(&color_input, window, |this, state, event, _, cx| {
            if matches!(event, InputEvent::Change) {
                this.color_hex = state.read(cx).value();
                cx.notify();
            }
        });

        let view = Self {
            scheme: initial_scheme,
            clicks: 0,
            segment_ix: 0,
            switch_on: true,
            switch_disabled: false,
            check_on: true,
            disclosure_open: true,
            dialog_count: 0,
            input_normal,
            input_error,
            input_readonly,
            input_disabled,
            select_normal,
            select_empty,
            color_input,
            color_hex: initial_hex,
            number_val: 16.0,
            slider_val: 72.0,
            sample_path: "D:\\MediaTools\\Output\\2026\\Commercial_Shoot\\Exports".into(),
            canvas_viewport: CanvasViewport::default(),
            stage_split: 0.5,
            stage_mode: MediaCompareMode::Wipe,
            grid_selected: 0,
            ime_text: "".into(),
            _sub: sub,
            _color_sub: color_sub,
        };
        view.apply_scheme(initial_scheme, cx);
        view
    }

    pub fn focus_ime_input(&self, window: &mut Window, cx: &mut Context<Self>) {
        use gpui_kit::Focusable as _;
        window.focus(&self.input_normal.focus_handle(cx), cx);
    }

    fn apply_scheme(&self, scheme: Scheme, cx: &mut Context<Self>) {
        let accent = rgb_hex(DEFAULT_ACCENT_RGB);
        let tokens = match scheme {
            Scheme::Light => Tokens::light(accent),
            Scheme::Dark => Tokens::dark(accent),
            Scheme::HighContrast => Tokens::high_contrast(SystemColors::default()),
        };
        mt_ui::apply(tokens, cx);
    }

    fn switch_scheme(&mut self, scheme: Scheme, cx: &mut Context<Self>) {
        self.scheme = scheme;
        self.apply_scheme(scheme, cx);
        cx.notify();
    }

    fn section_title(label: &'static str, cx: &mut Context<Self>) -> impl IntoElement {
        let tokens = *cx.tokens();
        div()
            .text_size(px(font_size::LABEL))
            .font_weight(FontWeight::SEMIBOLD)
            .text_color(tokens.text.secondary)
            .pb(px(6.0))
            .child(label)
    }
}

impl Render for GalleryView {
    fn render(&mut self, window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let tokens = *cx.tokens();
        let viewport = window.viewport_size();
        let width_px = f32::from(viewport.width);
        let width_class = WidthClass::from_width(width_px);
        let width_label = match width_class {
            WidthClass::Narrow => format!("窄窗 ({width_px:.0}px)"),
            WidthClass::Medium => format!("中窗 ({width_px:.0}px)"),
            WidthClass::Wide => format!("宽窗 ({width_px:.0}px)"),
        };
        let scheme_ix = match self.scheme {
            Scheme::Light => 0,
            Scheme::Dark => 1,
            Scheme::HighContrast => 2,
        };
        let clicks = self.clicks;
        let dialog_count = self.dialog_count;
        let ime_preview = self.ime_text.clone();
        let entity = cx.entity().clone();

        let header_actions = vec![
            div()
                .w(px(240.0))
                .child(
                    Segmented::new("GallerySchemeSwitch", ["浅色", "深色", "高对比"], scheme_ix)
                        .on_change(cx.listener(|this, ix, _, cx| {
                            let next = match *ix {
                                1 => Scheme::Dark,
                                2 => Scheme::HighContrast,
                                _ => Scheme::Light,
                            };
                            this.switch_scheme(next, cx);
                        })),
                )
                .into_any_element(),
        ];

        let input_normal = self.input_normal.clone();
        let input_error = self.input_error.clone();
        let input_readonly = self.input_readonly.clone();
        let input_disabled = self.input_disabled.clone();
        let select_normal = self.select_normal.clone();
        let select_empty = self.select_empty.clone();
        let segment_ix = self.segment_ix;
        let switch_on = self.switch_on;
        let switch_disabled = self.switch_disabled;
        let check_on = self.check_on;
        let disclosure_open = self.disclosure_open;
        let color_input = self.color_input.clone();
        let color_hex = self.color_hex.clone();
        let number_val = self.number_val;
        let slider_val = self.slider_val;
        let sample_path = self.sample_path.clone();
        let canvas_viewport = self.canvas_viewport;

        let button_section = Card::new()
            .child(Self::section_title(
                "1. Button · IconButton · B1 按下下移 1px",
                cx,
            ))
            .child(
                div()
                    .flex()
                    .flex_row()
                    .flex_wrap()
                    .items_center()
                    .gap(px(space::SM))
                    .child(
                        Button::new("GalleryBtnPrimary", "主按钮 Primary")
                            .primary()
                            .icon(Icon::FormatConvert)
                            .on_click(cx.listener(|this, _, _, cx| {
                                this.clicks += 1;
                                cx.notify();
                            })),
                    )
                    .child(
                        Button::new("GalleryBtnCta", "主操作 CTA")
                            .cta()
                            .on_click(cx.listener(|this, _, _, cx| {
                                this.clicks += 1;
                                cx.notify();
                            })),
                    )
                    .child(
                        Button::new("GalleryBtnSecondary", "次按钮 Secondary")
                            .secondary()
                            .on_click(cx.listener(|this, _, _, cx| {
                                this.clicks += 1;
                                cx.notify();
                            })),
                    )
                    .child(Button::new("GalleryBtnCompact", "紧凑 Compact").compact())
                    .child(Button::new("GalleryBtnGhost", "幽灵 Ghost").ghost())
                    .child(
                        Button::new("GalleryBtnDanger", "危险操作")
                            .danger()
                            .icon(Icon::Trash)
                            .on_click(move |_, window, cx| {
                                let ent = entity.clone();
                                confirm(
                                    ConfirmSpec {
                                        title: "清空测试队列".into(),
                                        consequence:
                                            "清空后将移除当前全部待处理条目，原磁盘文件不受影响。"
                                                .into(),
                                        confirm: "清空队列".into(),
                                        cancel: "保留条目".into(),
                                        danger: true,
                                        on_confirm: Rc::new(move |_, cx| {
                                            ent.update(cx, |this, cx| {
                                                this.dialog_count += 1;
                                                cx.notify();
                                            });
                                        }),
                                    },
                                    window,
                                    cx,
                                );
                            }),
                    )
                    .child(
                        Button::new("GalleryBtnDisabled", "禁用态")
                            .primary()
                            .disabled(true),
                    )
                    .child(
                        Button::new("GalleryBtnBusy", "忙碌态")
                            .secondary()
                            .busy(true),
                    )
                    .child(
                        IconButton::new("GalleryIconSearch", Icon::Search, "全局搜索").on_click(
                            cx.listener(|this, _, _, cx| {
                                this.clicks += 1;
                                cx.notify();
                            }),
                        ),
                    )
                    .child(IconButton::new("GalleryIconGhost", Icon::History, "历史记录").ghost())
                    .child(
                        IconButton::new("GalleryIconDisabled", Icon::Trash, "已禁用图标钮")
                            .disabled(true),
                    )
                    .child(
                        div()
                            .text_size(px(font_size::CAPTION))
                            .text_color(tokens.text.tertiary)
                            .child(format!("点击计数：{clicks} · 确认框次数：{dialog_count}")),
                    ),
            );

        let form_section = Card::new()
            .child(Self::section_title(
                "2. TextField · Select · Segmented · Switch · Checkbox",
                cx,
            ))
            .child(
                div()
                    .flex()
                    .flex_col()
                    .gap(px(12.0))
                    .child(
                        div()
                            .flex()
                            .flex_col()
                            .gap(px(6.0))
                            .child(
                                TextField::new("GalleryInputNormal", &input_normal)
                                    .prefix(Icon::Search),
                            )
                            .child(
                                div()
                                    .text_size(px(font_size::CAPTION))
                                    .text_color(tokens.text.tertiary)
                                    .child(format!(
                                        "实时输入回显：{}",
                                        if ime_preview.is_empty() {
                                            "（空）"
                                        } else {
                                            ime_preview.as_ref()
                                        }
                                    )),
                            ),
                    )
                    .child(
                        div()
                            .flex()
                            .flex_row()
                            .flex_wrap()
                            .gap(px(space::SM))
                            .child(
                                div().flex_1().min_w(px(220.0)).child(
                                    TextField::new("GalleryInputError", &input_error)
                                        .error(Some("路径包含非法字符，请检查输出目录。".into())),
                                ),
                            )
                            .child(
                                div().flex_1().min_w(px(220.0)).child(
                                    TextField::new("GalleryInputReadonly", &input_readonly)
                                        .readonly(true),
                                ),
                            )
                            .child(
                                div().flex_1().min_w(px(220.0)).child(
                                    TextField::new("GalleryInputDisabled", &input_disabled)
                                        .disabled(true),
                                ),
                            ),
                    )
                    .child(
                        div()
                            .flex()
                            .flex_row()
                            .flex_wrap()
                            .gap(px(space::SM))
                            .child(
                                div().flex_1().min_w(px(200.0)).child(
                                    Select::new("GallerySelectNormal", &select_normal)
                                        .placeholder("选择目标格式"),
                                ),
                            )
                            .child(
                                div().flex_1().min_w(px(200.0)).child(
                                    Select::new("GallerySelectEmpty", &select_empty)
                                        .placeholder("空列表下拉"),
                                ),
                            )
                            .child(div().flex_1().min_w(px(200.0)).child(
                                Select::new("GallerySelectDisabled", &select_normal).disabled(true),
                            )),
                    )
                    .child(
                        div()
                            .flex()
                            .flex_row()
                            .flex_wrap()
                            .items_center()
                            .gap(px(space::MD))
                            .child(
                                div().w(px(280.0)).child(
                                    Segmented::new(
                                        "GallerySegmented",
                                        ["全部", "音频", "视频", "图片"],
                                        segment_ix,
                                    )
                                    .on_change(cx.listener(
                                        |this, ix, _, cx| {
                                            this.segment_ix = *ix;
                                            cx.notify();
                                        },
                                    )),
                                ),
                            )
                            .child(
                                div().w(px(180.0)).child(
                                    Segmented::new("GallerySegmentedDisabled", ["开", "关"], 0)
                                        .disabled(true),
                                ),
                            )
                            .child(
                                Switch::new("GallerySwitchOn", switch_on, "跟随系统强调色")
                                    .on_change(cx.listener(|this, next, _, cx| {
                                        this.switch_on = *next;
                                        cx.notify();
                                    })),
                            )
                            .child(
                                Switch::new("GallerySwitchDisabled", switch_disabled, "禁用开关")
                                    .disabled(true),
                            )
                            .child(
                                Checkbox::new("GalleryCheckbox", check_on, "自动导出文案")
                                    .on_change(cx.listener(|this, next, _, cx| {
                                        this.check_on = *next;
                                        cx.notify();
                                    })),
                            )
                            .child(
                                Checkbox::new("GalleryCheckboxDisabled", true, "禁用复选")
                                    .disabled(true),
                            ),
                    ),
            );

        let layout_section = Card::new()
            .child(Self::section_title(
                "3. SettingRow · Disclosure · Badge · ProgressLine",
                cx,
            ))
            .child(
                SettingRow::new(
                    "GalleryRowSwitch",
                    "开机自启后最小化到托盘",
                    Switch::new("GalleryRowSwitchCtrl", switch_on, "").on_change(cx.listener(
                        |this, next, _, cx| {
                            this.switch_on = *next;
                            cx.notify();
                        },
                    )),
                )
                .note("手动打开时始终显示主界面")
                .keep_inline(true),
            )
            .child(
                SettingRow::new(
                    "GalleryRowAction",
                    "配置备份与迁移",
                    Button::new("GalleryRowExport", "导出配置").compact(),
                )
                .note("单个 JSON 导出全部设置，含凭证请勿外发")
                .divider(false),
            )
            .child(
                div().pt(px(8.0)).child(
                    Disclosure::new(
                        "GalleryDisclosure",
                        "高级输出选项（Expander）",
                        disclosure_open,
                    )
                    .on_toggle(cx.listener(|this, open, _, cx| {
                        this.disclosure_open = *open;
                        cx.notify();
                    }))
                    .child(
                        div()
                            .flex()
                            .flex_row()
                            .flex_wrap()
                            .gap(px(space::SM))
                            .child(Badge::new("默认", BadgeTone::Neutral))
                            .child(Badge::new("强调", BadgeTone::Accent))
                            .child(Badge::new("转换中", BadgeTone::Info))
                            .child(Badge::new("已完成", BadgeTone::Success))
                            .child(Badge::new("需确认", BadgeTone::Warning))
                            .child(Badge::new("失败", BadgeTone::Error)),
                    )
                    .child(
                        div()
                            .flex()
                            .flex_col()
                            .gap(px(8.0))
                            .pt(px(4.0))
                            .child(ProgressLine::new("GalleryProgressDet", Some(68.0)))
                            .child(ProgressLine::new("GalleryProgressIndet", None)),
                    ),
                ),
            );

        let feedback_section = Card::new()
            .child(Self::section_title(
                "4. InlineNotice · EmptyState · ConfirmDialog（点击上方危险钮触发）",
                cx,
            ))
            .child(
                div()
                    .flex()
                    .flex_col()
                    .gap(px(space::SM))
                    .child(InlineNotice::new(
                        NoticeSeverity::Info,
                        "正在后台扫描",
                        "保留现有缓存并实时同步变更。",
                    ))
                    .child(InlineNotice::new(
                        NoticeSeverity::Success,
                        "转换完成",
                        "已输出 12 个无损文件至目标目录。",
                    ))
                    .child(
                        InlineNotice::new(
                            NoticeSeverity::Warning,
                            "缺少外部工具",
                            "尚未下载 libmpv，分离 LUT 仅提供静帧预览。",
                        )
                        .action(Button::new("GalleryNoticeAction", "前往设置下载").compact()),
                    )
                    .child(InlineNotice::new(
                        NoticeSeverity::Error,
                        "写入失败",
                        "目标目录权限不足，原文件未改动。",
                    ))
                    .child(EmptyState::new(
                        Icon::Lut,
                        "拖入视频或静帧开始预览",
                        "支持常见视频格式与 .cube 3D LUT 文件。",
                    )),
            );

        let phase2_inputs_section = Card::new()
            .child(Self::section_title(
                "5. NumberField · Slider（T8 高对比）· ColorField · PathField",
                cx,
            ))
            .child(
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
                            .gap(px(space::MD))
                            .child(
                                div().w(px(180.0)).child(
                                    NumberField::new(
                                        "GalleryNumberField",
                                        number_val,
                                        0.0,
                                        120.0,
                                        2.0,
                                    )
                                    .unit("px")
                                    .zero_label("自动")
                                    .on_change(cx.listener(
                                        |this, next: &f64, _, cx| {
                                            this.number_val = *next;
                                            cx.notify();
                                        },
                                    )),
                                ),
                            )
                            .child(
                                div().flex_1().min_w(px(240.0)).child(
                                    Slider::new("GallerySlider", slider_val, 0.0, 100.0)
                                        .step(1.0)
                                        .default_value(72.0)
                                        .readout(format!("{slider_val:.0}%"))
                                        .on_change(cx.listener(|this, next: &f64, _, cx| {
                                            this.slider_val = *next;
                                            cx.notify();
                                        })),
                                ),
                            ),
                    )
                    .child(
                        ColorField::new("GalleryColorField", &color_input, color_hex)
                            .on_pick_preset(cx.listener(|this, hex: &SharedString, window, cx| {
                                this.color_hex = hex.clone();
                                this.color_input.update(cx, |s, cx| {
                                    s.set_value(hex.clone(), window, cx);
                                });
                                cx.notify();
                            })),
                    )
                    .child(
                        PathField::new("GalleryPathField", sample_path)
                            .on_choose(
                                "GalleryPathChoose",
                                "更改目录",
                                cx.listener(|this, _, _, cx| {
                                    this.clicks += 1;
                                    cx.notify();
                                }),
                            )
                            .on_open(
                                "GalleryPathOpen",
                                cx.listener(|this, _, _, cx| {
                                    this.clicks += 1;
                                    cx.notify();
                                }),
                            )
                            .on_reset(
                                "GalleryPathReset",
                                cx.listener(|this, _, _, cx| {
                                    this.sample_path = "".into();
                                    cx.notify();
                                }),
                            ),
                    ),
            );

        let phase2_media_section = Card::new()
            .child(Self::section_title(
                "6. DropZone · QueueList（虚拟列表）· CanvasSurface（缩放舞台）",
                cx,
            ))
            .child(
                div()
                    .flex()
                    .flex_col()
                    .gap(px(12.0))
                    .child(
                        DropZone::new(
                            "GalleryDropZone",
                            Icon::Upload,
                            "拖入音视频、图片或加密音乐文件",
                            "支持批量文件与文件夹，点击或拖入即可加入队列",
                        )
                        .compact(true)
                        .action(Button::new("GalleryDropPick", "添加文件").compact()),
                    )
                    .child(
                        QueueList::new("GalleryQueueList", 40, 44.0, move |idx, _, cx| {
                            let t = *cx.tokens();
                            div()
                                .w_full()
                                .h_full()
                                .px(px(12.0))
                                .border_b_1()
                                .border_color(t.border.subtle)
                                .flex()
                                .flex_row()
                                .items_center()
                                .justify_between()
                                .child(
                                    div()
                                        .text_size(px(font_size::BODY))
                                        .text_color(t.text.primary)
                                        .child(format!("示例素材_{:03}.wav → FLAC 无损", idx + 1)),
                                )
                                .child(Badge::new("队列中", BadgeTone::Neutral))
                                .into_any_element()
                        })
                        .height(176.0),
                    )
                    .child(
                        div().w_full().h(px(180.0)).child(
                            CanvasSurface::new("GalleryCanvasSurface", canvas_viewport)
                                .content(
                                    div()
                                        .size_full()
                                        .flex()
                                        .items_center()
                                        .justify_center()
                                        .child(
                                            div()
                                                .px(px(18.0))
                                                .py(px(12.0))
                                                .rounded(px(8.0))
                                                .bg(tokens.surface.card)
                                                .border_1()
                                                .border_color(tokens.border.normal)
                                                .text_size(px(font_size::CAPTION))
                                                .text_color(tokens.text.secondary)
                                                .child(format!(
                                                    "画布舞台预览 · 缩放 {}%",
                                                    (canvas_viewport.zoom * 100.0).round() as i32
                                                )),
                                        ),
                                )
                                .on_viewport_change(cx.listener(
                                    |this, next: &CanvasViewport, _, cx| {
                                        this.canvas_viewport = *next;
                                        cx.notify();
                                    },
                                ))
                                .on_fit(cx.listener(|this, _, _, cx| {
                                    this.canvas_viewport = CanvasViewport::default();
                                    cx.notify();
                                })),
                        ),
                    ),
            );

        let stage_split = self.stage_split;
        let stage_mode = self.stage_mode;
        let grid_selected = self.grid_selected;
        let phase3_media_section = Card::new().child(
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
                                .child("阶段 3 媒体组件（MediaStage · MediaGrid）"),
                        )
                        .child(Badge::new("MediaStage + MediaGrid", BadgeTone::Accent)),
                )
                .child(
                    div().h(px(160.0)).w_full().child(
                        MediaStage::new("GalleryMediaStage")
                            .compare_mode(stage_mode)
                            .fit_mode(MediaFitMode::Fit)
                            .split_ratio(stage_split)
                            .labels("原片", "分离 LUT")
                            .empty_placeholder(EmptyState::new(
                                Icon::Lut,
                                "媒体对比舞台（MediaStage）",
                                "支持滑动分屏、并排对照、仅原图/结果、按住看原图与拖入媒体",
                            ))
                            .on_split_change(cx.listener(|this, r: &f32, _, cx| {
                                this.stage_split = *r;
                                cx.notify();
                            })),
                    ),
                )
                .child(
                    MediaGrid::new("GalleryMediaGrid")
                        .child(
                            MediaGridCard::new("GalleryMediaCard0", "片段 01 · 4K60 横屏")
                                .subtitle("3840×2160 · 12.4s")
                                .selected(grid_selected == 0)
                                .top_left_badge(Badge::new("视频", BadgeTone::Accent))
                                .placeholder(Icon::Film.element(22.0))
                                .on_click(cx.listener(|this, _, _, cx| {
                                    this.grid_selected = 0;
                                    cx.notify();
                                })),
                        )
                        .child(
                            MediaGridCard::new("GalleryMediaCard1", "样片 02 · 竖屏封面")
                                .subtitle("2160×3840 · PNG")
                                .selected(grid_selected == 1)
                                .top_left_badge(Badge::new("图片", BadgeTone::Success))
                                .placeholder(Icon::Image.element(22.0))
                                .on_click(cx.listener(|this, _, _, cx| {
                                    this.grid_selected = 1;
                                    cx.notify();
                                })),
                        ),
                ),
        );

        div()
            .size_full()
            .bg(tokens.surface.window)
            .text_color(tokens.text.primary)
            .text_size(px(font_size::BODY))
            .overflow_y_scrollbar()
            .child(
                PageScaffold::new("MediaTools 组件画廊（mt-gallery）")
                    .subtitle(format!(
                        "25 组组件（阶段 1 基础 + 阶段 2 样板 + 阶段 3 媒体舞台/网格）· {width_label}"
                    ))
                    .badge(Badge::new("v1.2.0 · gpui-fast", BadgeTone::Accent))
                    .insets(layout::FORMAT_CONVERT_INSETS)
                    .actions(header_actions)
                    .body(move |_| {
                        div()
                            .flex()
                            .flex_col()
                            .gap(px(space::MD))
                            .child(button_section)
                            .child(form_section)
                            .child(layout_section)
                            .child(feedback_section)
                            .child(phase2_inputs_section)
                            .child(phase2_media_section)
                            .child(phase3_media_section)
                    }),
            )
    }
}
