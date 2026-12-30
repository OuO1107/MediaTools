#![allow(clippy::unwrap_used)]

use gpui_kit::component::Theme;
use gpui_kit::test::{TestEventExt, TestWindowExt};
use gpui_kit::{
    App, AppContext as _, Bounds, Context, Entity, IntoElement, MouseButton, ParentElement as _,
    Render, SharedString, Styled as _, TestAppContext, Window, WindowBounds, WindowOptions, div,
    px, size,
};
use mt_ui::{
    ActiveTokens as _, Badge, BadgeTone, Button, Card, Checkbox, ConfirmSpec, DEFAULT_ACCENT_RGB,
    Disclosure, EmptyState, Icon, IconButton, IndexPath, InlineNotice, InputState, NoticeSeverity,
    PRESS_OFFSET, PageScaffold, ProgressLine, Scheme, SearchableVec, Segmented, Select,
    SelectState, SettingRow, Switch, SystemColors, TextField, Tokens, confirm,
    perceived_brightness_255, rgb_hex,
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
    })
    .unwrap();
}
