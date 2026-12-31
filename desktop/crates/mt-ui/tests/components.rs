#![allow(clippy::unwrap_used)]

use gpui_kit::component::Theme;
use gpui_kit::test::{TestEventExt, TestWindowExt};
use gpui_kit::{
    App, AppContext as _, Bounds, Context, Entity, IntoElement, MouseButton, ParentElement as _,
    Render, SharedString, Styled as _, TestAppContext, Window, WindowBounds, WindowOptions, div,
    px, size,
};
use mt_ui::{
    ACCENT_PRESETS, ActiveTokens as _, Badge, BadgeTone, Button, CanvasSurface, CanvasViewport,
    Card, Checkbox, ColorField, ConfirmSpec, DEFAULT_ACCENT_RGB, Disclosure, DropZone, EmptyState,
    Icon, IconButton, IndexPath, InlineNotice, InputState, NoticeSeverity, NumberField,
    PRESS_OFFSET, PageScaffold, PathField, ProgressLine, QueueList, Scheme, SearchableVec,
    Segmented, Select, SelectState, SettingRow, Slider, Switch, SystemColors, TextField, Tokens,
    confirm, perceived_brightness_255, rgb_hex,
};
use std::cell::Cell;
use std::rc::Rc;

struct ComponentHarness {
    clicks: Rc<Cell<usize>>,
    disabled_clicks: Rc<Cell<usize>>,
    busy_clicks: Rc<Cell<usize>>,
    icon_clicks: Rc<Cell<usize>>,
    confirmed: Rc<Cell<usize>>,
    segment: usize,
    switched: bool,
    checked: bool,
    disclosure_open: bool,
    input: Entity<InputState>,
    select: Entity<SelectState<SearchableVec<SharedString>>>,
}

impl ComponentHarness {
    fn new(window: &mut Window, cx: &mut Context<Self>) -> Self {
        let input = cx.new(|cx| InputState::new(window, cx).placeholder("输入测试"));
        let select = cx.new(|cx| {
            SelectState::new(
                SearchableVec::new(vec!["FLAC".into(), "WAV".into(), "MP3".into()]),
                Some(IndexPath::default()),
                window,
                cx,
            )
        });
        Self {
            clicks: Rc::new(Cell::new(0)),
            disabled_clicks: Rc::new(Cell::new(0)),
            busy_clicks: Rc::new(Cell::new(0)),
            icon_clicks: Rc::new(Cell::new(0)),
            confirmed: Rc::new(Cell::new(0)),
            segment: 0,
            switched: false,
            checked: false,
            disclosure_open: false,
            input,
            select,
        }
    }
}

impl Render for ComponentHarness {
    fn render(&mut self, _: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let clicks = self.clicks.clone();
        let disabled_clicks = self.disabled_clicks.clone();
        let busy_clicks = self.busy_clicks.clone();
        let icon_clicks = self.icon_clicks.clone();
        let confirmed = self.confirmed.clone();
        let segment = self.segment;
        let switched = self.switched;
        let checked = self.checked;
        let disclosure_open = self.disclosure_open;
        let input = self.input.clone();
        let select = self.select.clone();

        let on_seg = cx.listener(|this, ix: &usize, _, cx| {
            this.segment = *ix;
            cx.notify();
        });
        let on_switch = cx.listener(|this, next: &bool, _, cx| {
            this.switched = *next;
            cx.notify();
        });
        let on_check = cx.listener(|this, next: &bool, _, cx| {
            this.checked = *next;
            cx.notify();
        });
        let on_disc = cx.listener(|this, open: &bool, _, cx| {
            this.disclosure_open = *open;
            cx.notify();
        });

        PageScaffold::new("组件自测")
            .subtitle("阶段 1 自动化验收")
            .badge(Badge::new("转换中", BadgeTone::Info))
            .body(move |_| {
                Card::new()
                    .child(
                        div()
                            .flex()
                            .flex_row()
                            .gap(px(8.0))
                            .child(Button::new("TestPrimaryBtn", "保存").primary().on_click(
                                move |_, _, _| {
                                    clicks.set(clicks.get() + 1);
                                },
                            ))
                            .child(Button::new("TestSiblingBtn", "取消").secondary())
                            .child(
                                Button::new("TestDisabledBtn", "禁用")
                                    .secondary()
                                    .disabled(true)
                                    .on_click(move |_, _, _| {
                                        disabled_clicks.set(disabled_clicks.get() + 1);
                                    }),
                            )
                            .child(
                                Button::new("TestBusyBtn", "处理中")
                                    .primary()
                                    .busy(true)
                                    .on_click(move |_, _, _| {
                                        busy_clicks.set(busy_clicks.get() + 1);
                                    }),
                            )
                            .child(
                                IconButton::new("TestIconBtn", Icon::Search, "搜索").on_click(
                                    move |_, _, _| {
                                        icon_clicks.set(icon_clicks.get() + 1);
                                    },
                                ),
                            )
                            .child(Button::new("TestDialogBtn", "删除").danger().on_click(
                                move |_, window, cx| {
                                    let c = confirmed.clone();
                                    confirm(
                                        ConfirmSpec {
                                            title: "确认删除".into(),
                                            consequence: "删除后将无法恢复该预设。".into(),
                                            confirm: "确认删除".into(),
                                            cancel: "保留预设".into(),
                                            danger: true,
                                            on_confirm: Rc::new(move |_, _| {
                                                c.set(c.get() + 1);
                                            }),
                                        },
                                        window,
                                        cx,
                                    );
                                },
                            )),
                    )
                    .child(
                        Segmented::new("TestSegmented", ["全部", "视频", "音频"], segment)
                            .on_change(on_seg),
                    )
                    .child(
                        SettingRow::new(
                            "TestSettingRow",
                            "开机自启",
                            Switch::new("TestSwitch", switched, "启用").on_change(on_switch),
                        )
                        .note("仅在系统开机自启时生效")
                        .keep_inline(true),
                    )
                    .child(Checkbox::new("TestCheckbox", checked, "记住选择").on_change(on_check))
                    .child(TextField::new("TestInput", &input))
                    .child(Select::new("TestSelect", &select))
                    .child(
                        Disclosure::new("TestDisclosure", "高级设置", disclosure_open)
                            .on_toggle(on_disc)
                            .child("隐藏项内容"),
                    )
                    .child(ProgressLine::new("TestProgress", Some(42.0)))
                    .child(InlineNotice::new(
                        NoticeSeverity::Info,
                        "提示",
                        "所有组件已挂载",
                    ))
                    .child(EmptyState::new(
                        Icon::FormatConvert,
                        "暂无任务",
                        "拖入文件开始转换",
                    ))
            })
    }
}

#[gpui_kit::test]
fn theme_separates_primary_accent_from_bw_button_primary(cx: &mut TestAppContext) {
    cx.update(|cx: &mut App| {
        mt_ui::init(cx);
        let accent = rgb_hex(DEFAULT_ACCENT_RGB);

        mt_ui::apply(Tokens::light(accent), cx);
        let light = *cx.tokens();
        assert_eq!(light.scheme, Scheme::Light);
        assert!(perceived_brightness_255(light.surface.window) > 220.0);
        let theme = Theme::global(cx);
        assert_eq!(theme.colors.primary, light.accent.base);
        assert_eq!(theme.colors.button_primary, light.action.primary);
        assert_ne!(
            theme.colors.primary, theme.colors.button_primary,
            "开关强调色与主按钮黑白对调色必须分离"
        );
        assert_eq!(theme.font_size, px(16.0));

        mt_ui::apply(Tokens::dark(accent), cx);
        let dark = *cx.tokens();
        assert_eq!(dark.scheme, Scheme::Dark);
        assert!(perceived_brightness_255(dark.surface.window) < 40.0);
        let theme = Theme::global(cx);
        assert_eq!(theme.colors.primary, dark.accent.base);
        assert_eq!(theme.colors.button_primary, dark.action.primary);

        let sys = SystemColors::default();
        mt_ui::apply(Tokens::high_contrast(sys), cx);
        let hc = *cx.tokens();
        assert_eq!(hc.scheme, Scheme::HighContrast);
        assert_eq!(hc.slider.track, sys.window_text);
        assert_eq!(hc.slider.fill, sys.highlight);
        assert_eq!(hc.notice.info_icon, sys.window_text);
    });
}

#[gpui_kit::test]
async fn buttons_switches_and_interactive_controls_behave_accurately(cx: &mut TestAppContext) {
    cx.update(mt_ui::init);
    let (handle, view) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(1100.0), px(900.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| ComponentHarness::new(window, cx)),
            )
        })
        .await
        .expect("open test window");

    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);

        // 无障碍名验证
        assert_eq!(window.find("TestPrimaryBtn").label(), Some("保存"));
        assert_eq!(window.find("TestIconBtn").label(), Some("搜索"));
        assert_eq!(PRESS_OFFSET, px(1.0));

        // B1 按下行为验证：按下下移精确 1px，相邻兄弟按钮坐标零位移，松手恢复并回调 1 次
        let btn_bounds_before = window.find("TestPrimaryBtn").bounds();
        let sibling_before = window.find("TestSiblingBtn").bounds();
        let btn_center = btn_bounds_before.center();

        window.pointer_down(btn_center, MouseButton::Left, cx);
        let btn_bounds_pressed = window.find("TestPrimaryBtn").bounds();
        let sibling_pressed = window.find("TestSiblingBtn").bounds();
        assert_eq!(
            btn_bounds_pressed.top() - btn_bounds_before.top(),
            PRESS_OFFSET,
            "B1: 按钮按下必须整体下移 1px"
        );
        assert_eq!(
            sibling_pressed, sibling_before,
            "B1: 按钮下移不得挤动相邻元素"
        );

        window.pointer_up(btn_center, MouseButton::Left, cx);
        let btn_bounds_after = window.find("TestPrimaryBtn").bounds();
        assert_eq!(btn_bounds_after.top(), btn_bounds_before.top());
        assert_eq!(view.read(cx).clicks.get(), 1);

        // 键盘触发（点击后已聚焦，按空格/回车均只触发一次且按下期间下移 1px）
        window.key_down("space", false, cx);
        let btn_kb_pressed = window.find("TestPrimaryBtn").bounds();
        assert_eq!(btn_kb_pressed.top() - btn_bounds_before.top(), PRESS_OFFSET);
        window.key_up("space", cx);
        assert_eq!(
            window.find("TestPrimaryBtn").bounds().top(),
            btn_bounds_before.top()
        );
        assert_eq!(view.read(cx).clicks.get(), 2);

        window.key_down("enter", false, cx);
        assert_eq!(
            window.find("TestPrimaryBtn").bounds().top() - btn_bounds_before.top(),
            PRESS_OFFSET
        );
        window.key_up("enter", cx);
        assert_eq!(view.read(cx).clicks.get(), 3);

        // 禁用与忙碌按钮点击不触发回调，也不下移
        let disabled_before = window.find("TestDisabledBtn").bounds();
        window.pointer_down(disabled_before.center(), MouseButton::Left, cx);
        assert_eq!(
            window.find("TestDisabledBtn").bounds().top(),
            disabled_before.top()
        );
        window.pointer_up(disabled_before.center(), MouseButton::Left, cx);
        window.click("TestBusyBtn", cx);
        assert_eq!(view.read(cx).disabled_clicks.get(), 0);
        assert_eq!(view.read(cx).busy_clicks.get(), 0);

        // IconButton 点击回调一次
        window.click("TestIconBtn", cx);
        assert_eq!(view.read(cx).icon_clicks.get(), 1);

        // Segmented 切换
        window.click("TestSegmented-1", cx);
        assert_eq!(view.read(cx).segment, 1);

        // Switch / Checkbox / Disclosure 切换
        window.click("TestSwitch", cx);
        window.click("TestCheckbox", cx);
        window.click("TestDisclosure", cx);
        assert!(view.read(cx).switched);
        assert!(view.read(cx).checked);
        assert!(view.read(cx).disclosure_open);

        // TextField 点击聚焦与中文输入
        window.click("TestInput", cx);
        window.input("摄影工具", cx);
        assert_eq!(window.find("TestInput").value(), Some("摄影工具"));

        // S1：确认弹窗必须渲染确认/取消按钮，取消不触发回调。
        window.click("TestDialogBtn", cx);
        window.render_frame(cx);
        assert_eq!(window.find("ok").label(), Some("确认删除"));
        assert_eq!(window.find("cancel").label(), Some("保留预设"));
        window.click("cancel", cx);
        window.render_frame(cx);
        assert_eq!(view.read(cx).confirmed.get(), 0);
    })
    .unwrap();

    // S1：等待初始焦点落定后，点击确认必须触发回调一次。
    cx.run_until_parked();
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        window.click("TestDialogBtn", cx);
        window.render_frame(cx);
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        window.click("ok", cx);
        window.render_frame(cx);
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle, |_, _, cx| {
        assert_eq!(view.read(cx).confirmed.get(), 1);
    })
    .unwrap();
}

struct Phase2ComponentsHarness {
    number_val: f64,
    slider_val: f64,
    color_input: Entity<InputState>,
    color_hex: SharedString,
    path_val: SharedString,
    viewport: CanvasViewport,
    drop_clicks: usize,
}

impl Phase2ComponentsHarness {
    fn new(window: &mut Window, cx: &mut Context<Self>) -> Self {
        let initial_hex: SharedString = ACCENT_PRESETS[0].hex.into();
        let color_input = cx.new(|cx| {
            let mut s = InputState::new(window, cx);
            s.set_value(initial_hex.clone(), window, cx);
            s
        });
        Self {
            number_val: 10.0,
            slider_val: 50.0,
            color_input,
            color_hex: initial_hex,
            path_val: "D:\\Exports\\Demo".into(),
            viewport: CanvasViewport::default(),
            drop_clicks: 0,
        }
    }
}

impl Render for Phase2ComponentsHarness {
    fn render(&mut self, _: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let number_val = self.number_val;
        let slider_val = self.slider_val;
        let color_input = self.color_input.clone();
        let color_hex = self.color_hex.clone();
        let path_val = self.path_val.clone();
        let viewport = self.viewport;

        div()
            .flex()
            .flex_col()
            .gap(px(8.0))
            .p(px(12.0))
            .child(
                NumberField::new("P2Num", number_val, 0.0, 20.0, 2.0)
                    .unit("px")
                    .on_change(cx.listener(|this, v: &f64, _, cx| {
                        this.number_val = *v;
                        cx.notify();
                    })),
            )
            .child(
                Slider::new("P2Slider", slider_val, 0.0, 100.0)
                    .step(5.0)
                    .default_value(25.0)
                    .on_change(cx.listener(|this, v: &f64, _, cx| {
                        this.slider_val = *v;
                        cx.notify();
                    })),
            )
            .child(
                ColorField::new("P2Color", &color_input, color_hex).on_pick_preset(cx.listener(
                    |this, hex: &SharedString, window, cx| {
                        this.color_hex = hex.clone();
                        this.color_input.update(cx, |s, cx| {
                            s.set_value(hex.clone(), window, cx);
                        });
                        cx.notify();
                    },
                )),
            )
            .child(PathField::new("P2Path", path_val).on_reset(
                "P2PathReset",
                cx.listener(|this, _, _, cx| {
                    this.path_val = "".into();
                    cx.notify();
                }),
            ))
            .child(
                DropZone::new("P2Drop", Icon::Upload, "拖入测试", "支持文件")
                    .compact(true)
                    .on_click(cx.listener(|this, _, _, cx| {
                        this.drop_clicks += 1;
                        cx.notify();
                    })),
            )
            .child(
                QueueList::new("P2Queue", 5, 32.0, |i, _, _| {
                    div().child(format!("Row {i}")).into_any_element()
                })
                .height(96.0),
            )
            .child(
                div().w(px(400.0)).h(px(160.0)).child(
                    CanvasSurface::new("P2Canvas", viewport)
                        .on_viewport_change(cx.listener(|this, vp: &CanvasViewport, _, cx| {
                            this.viewport = *vp;
                            cx.notify();
                        }))
                        .on_fit(cx.listener(|this, _, _, cx| {
                            this.viewport = CanvasViewport::default();
                            cx.notify();
                        })),
                ),
            )
    }
}

#[gpui_kit::test]
async fn phase2_template_components_handle_interactions_accurately(cx: &mut TestAppContext) {
    cx.update(mt_ui::init);
    let (handle, view) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(900.0), px(820.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| Phase2ComponentsHarness::new(window, cx)),
            )
        })
        .await
        .expect("open phase2 components test window");

    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);

        // NumberField +/- 按钮
        window.click("P2Num-inc", cx);
        assert_eq!(view.read(cx).number_val, 12.0);
        window.click("P2Num-dec", cx);
        assert_eq!(view.read(cx).number_val, 10.0);

        // Slider 点击右侧位置更新值
        let sb = window.find("P2Slider").bounds();
        let right_pt = gpui_kit::point(sb.left() + sb.size.width * 0.8, sb.center().y);
        window.pointer_down(right_pt, MouseButton::Left, cx);
        window.pointer_up(right_pt, MouseButton::Left, cx);
        assert!(
            view.read(cx).slider_val >= 75.0,
            "点击滑杆右侧应推进值，当前 {}",
            view.read(cx).slider_val
        );

        // ColorField 点击第二个预设色块
        window.click("P2Color-swatch-1", cx);
        assert_eq!(view.read(cx).color_hex.as_ref(), ACCENT_PRESETS[1].hex);

        // PathField 重置按钮清空路径
        window.click("P2PathReset", cx);
        assert!(view.read(cx).path_val.is_empty());

        // DropZone 点击触发回调
        window.click("P2Drop", cx);
        assert_eq!(view.read(cx).drop_clicks, 1);

        // CanvasSurface 放大与适应窗口
        window.click("P2Canvas-zoom-in", cx);
        assert!(view.read(cx).viewport.zoom > 1.05);
        window.click("P2Canvas-zoom-fit", cx);
        assert!((view.read(cx).viewport.zoom - 1.0).abs() < 1e-4);
    })
    .unwrap();
}
