//! 飞解析账号管理弹窗（`ParserAccountDialog`）。
//!
//! 该组件既可由媒体解析页内部打开，也可由设置页通过 [`open_parser_account_dialog`]
//! 直接创建并挂载到当前页面根节点（父容器需为 `relative()` 以便覆盖层铺满）。

use crate::app_state::AppState;
use gpui_kit::{
    App, AppContext as _, Context, Entity, Focusable as _, FontWeight, InteractiveElement,
    IntoElement, ParentElement as _, Render, SharedString, StatefulInteractiveElement, Styled as _,
    Task, TestSupportExt as _, Window, div, prelude::FluentBuilder as _, px,
};
use mt_services::ParserAuthCredentials;
use mt_ui::{
    ActiveTokens as _, Button, Icon, IconButton, InputState, TextField, font_size, radius, space,
};

/// 飞解析网站主页地址。
pub const FLYPARSE_HOME_URL: &str = "https://parse.flyinglife.cn/";

/// 账号弹窗中可显示的状态提示。
pub struct ParserAccountModal {
    /// 是否处于打开状态。
    pub open: bool,
    /// 邮箱输入框。
    pub email_input: Entity<InputState>,
    /// 密码输入框。
    pub password_input: Entity<InputState>,
    /// 密码当前是否掩码显示。
    pub masked: bool,
    /// 当前已保存的邮箱（无则为 `None`）。
    pub saved_email: Option<String>,
    /// 状态提示文案。
    pub status: SharedString,
    /// 状态提示是否为错误（决定文字颜色）。
    pub status_is_error: bool,
    /// 是否正在请求登录。
    pub is_logging_in: bool,
    pub login_task: Option<Task<()>>,
}

impl ParserAccountModal {
    /// 创建账号弹窗实体（默认关闭）。
    pub fn new(window: &mut Window, cx: &mut Context<Self>) -> Self {
        let email_input =
            cx.new(|cx| InputState::new(window, cx).placeholder("输入便捷下载账号邮箱"));
        let password_input = cx.new(|cx| {
            InputState::new(window, cx)
                .placeholder("输入账号密码")
                .masked(true)
        });
        let saved_email = cx
            .global::<AppState>()
            .parser
            .load_credentials()
            .map(|creds| creds.email)
            .filter(|email| !email.trim().is_empty());
        Self {
            open: false,
            email_input,
            password_input,
            masked: true,
            status: default_status(saved_email.is_some()),
            saved_email,
            status_is_error: false,
            is_logging_in: false,
            login_task: None,
        }
    }

    /// 公开字段读取当前邮箱值（便于测试与宿主同步）。
    pub fn email_value(&self, cx: &App) -> String {
        self.email_input.read(cx).value().to_string()
    }

    /// 公开字段读取当前密码值（便于测试与宿主同步）。
    pub fn password_value(&self, cx: &App) -> String {
        self.password_input.read(cx).value().to_string()
    }

    /// 打开弹窗并加载本机已保存凭据。
    pub fn open(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let creds = cx.global::<AppState>().parser.load_credentials();
        let email = creds.as_ref().map(|c| c.email.clone()).unwrap_or_default();
        let password = creds
            .as_ref()
            .map(|c| c.password.clone())
            .unwrap_or_default();
        let saved_email = (!email.trim().is_empty()).then(|| email.clone());
        let email_input = self.email_input.clone();
        email_input.update(cx, |input, cx| input.set_value(email, window, cx));
        let password_input = self.password_input.clone();
        password_input.update(cx, |input, cx| {
            input.set_value(password, window, cx);
            input.set_masked(true, window, cx);
        });
        self.masked = true;
        self.saved_email = saved_email.clone();
        self.status_is_error = false;
        self.status = default_status(saved_email.is_some());
        self.is_logging_in = false;
        self.open = true;
        let focus = self.email_input.focus_handle(cx);
        window.focus(&focus, cx);
        cx.notify();
    }

    /// 关闭弹窗（不撤销已保存凭据）。
    pub fn close(&mut self, cx: &mut Context<Self>) {
        self.open = false;
        self.is_logging_in = false;
        self.login_task = None;
        cx.notify();
    }

    /// 切换密码掩码显示。
    pub fn toggle_password_mask(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        self.masked = !self.masked;
        let masked = self.masked;
        let input = self.password_input.clone();
        input.update(cx, |input, cx| input.set_masked(masked, window, cx));
        cx.notify();
    }

    /// 仅保存账号密码到本机 DPAPI 加密存储（不发起登录请求）。
    pub fn save_only(&mut self, _window: &mut Window, cx: &mut Context<Self>) {
        let email = self.email_value(cx).trim().to_string();
        let password = self.password_value(cx);
        if email.is_empty() {
            self.set_error("请填写邮箱后再保存。", cx);
            return;
        }
        if password.is_empty() {
            self.set_error("请填写密码后再保存。", cx);
            return;
        }
        let creds = ParserAuthCredentials {
            email: email.clone(),
            password,
            session_id: String::new(),
        };
        let parser = cx.global::<AppState>().parser.clone();
        match parser.save_credentials(&creds) {
            Ok(()) => {
                self.saved_email = Some(email);
                self.status_is_error = false;
                self.status = SharedString::from("账号已加密保存在本机，下次解析时会自动登录。");
                cx.notify();
            }
            Err(err) => self.set_error(format!("保存账号失败：{err}"), cx),
        }
    }

    /// 保存并登录：后台调用 flyparse 登录，成功后保存加密会话。
    pub fn login(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if self.is_logging_in {
            return;
        }
        let email = self.email_value(cx).trim().to_string();
        let password = self.password_value(cx);
        if email.is_empty() {
            self.set_error("请填写邮箱后再登录。", cx);
            return;
        }
        if password.is_empty() {
            self.set_error("请填写密码后再登录。", cx);
            return;
        }
        self.is_logging_in = true;
        self.status_is_error = false;
        self.status = SharedString::from("正在登录飞解析账号…");
        cx.notify();
        let parser = cx.global::<AppState>().parser.clone();
        let email_for_task = email.clone();
        let task = cx.spawn_in(window, async move |this, cx| {
            let result = cx
                .background_executor()
                .spawn(async move { parser.flyparse_login(&email_for_task, &password) })
                .await;
            let _ = this.update_in(cx, |modal, _, cx| {
                modal.is_logging_in = false;
                match result {
                    Ok(_) => {
                        modal.saved_email = Some(email.clone());
                        modal.status_is_error = false;
                        modal.status =
                            SharedString::from("登录成功，解析时会自动复用本机加密会话。");
                    }
                    Err(err) => {
                        modal.status_is_error = true;
                        modal.status = SharedString::from(format!("登录失败：{err}"));
                    }
                }
                cx.notify();
            });
        });
        self.login_task = Some(task);
    }

    /// 清除本机保存的账号与登录态。
    pub fn clear_credentials(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let (paths, parser) = {
            let state = cx.global::<AppState>();
            (state.platform.paths.clone(), state.parser.clone())
        };
        let mut files = paths.parser_auth_candidates();
        let main_file = paths.parser_auth_dpapi_file();
        if !files.contains(&main_file) {
            files.push(main_file);
        }
        let mut failure: Option<String> = None;
        for file in files {
            match std::fs::remove_file(&file) {
                Ok(()) => {}
                Err(err) if err.kind() == std::io::ErrorKind::NotFound => {}
                Err(err) => {
                    failure = Some(format!("清除账号失败：{err}"));
                }
            }
        }
        if let Some(message) = failure {
            self.set_error(message, cx);
            return;
        }
        if parser.load_credentials().is_some() {
            self.set_error("清除账号失败：凭据仍存在，请检查本机权限。", cx);
            return;
        }
        let email_input = self.email_input.clone();
        email_input.update(cx, |input, cx| input.set_value("", window, cx));
        let password_input = self.password_input.clone();
        password_input.update(cx, |input, cx| input.set_value("", window, cx));
        self.saved_email = None;
        self.status_is_error = false;
        self.status = SharedString::from("已清除本机保存的账号信息。");
        cx.notify();
    }

    /// 打开飞解析网站主页。
    pub fn open_home_page(&mut self, cx: &mut Context<Self>) {
        let result = cx
            .global::<AppState>()
            .platform
            .shell
            .open_url(FLYPARSE_HOME_URL);
        match result {
            Ok(()) => {
                self.status_is_error = false;
                self.status = SharedString::from(format!("已打开网站主页：{FLYPARSE_HOME_URL}"));
            }
            Err(err) => {
                self.status_is_error = true;
                self.status = SharedString::from(format!("无法打开网站主页：{err}"));
            }
        }
        cx.notify();
    }

    fn set_error(&mut self, message: impl Into<SharedString>, cx: &mut Context<Self>) {
        self.status_is_error = true;
        self.status = message.into();
        cx.notify();
    }
}

fn default_status(has_saved: bool) -> SharedString {
    if has_saved {
        SharedString::from("已保存本机加密账号。")
    } else {
        SharedString::from("账号信息仅加密保存在本机。")
    }
}

/// 供设置页等外部入口直接创建并打开账号管理弹窗。
///
/// 调用方应把返回实体作为页面根节点（`relative()` 容器）的子节点挂载。
pub fn open_parser_account_dialog(window: &mut Window, cx: &mut App) -> Entity<ParserAccountModal> {
    let modal = cx.new(|cx| ParserAccountModal::new(window, cx));
    modal.update(cx, |modal, cx| modal.open(window, cx));
    modal
}

impl Render for ParserAccountModal {
    fn render(&mut self, _: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        if !self.open {
            return div().into_any_element();
        }
        let tokens = *cx.tokens();
        let saved = self.saved_email.clone();
        let status = self.status.clone();
        let status_is_error = self.status_is_error;
        let masked = self.masked;
        let is_logging_in = self.is_logging_in;

        div()
            .id("ParserAccountDialog")
            .test_support()
            .accessibility_id("ParserAccountDialog")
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
                    .w(px(440.0))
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
                            .flex()
                            .flex_row()
                            .items_center()
                            .justify_between()
                            .gap(px(space::SM))
                            .child(
                                div()
                                    .text_size(px(font_size::CARD_TITLE))
                                    .font_weight(FontWeight::SEMIBOLD)
                                    .text_color(tokens.text.primary)
                                    .child("账号管理"),
                            )
                            .child(
                                Button::new("ParserAccountOpenHomePageButton", "打开网站主页")
                                    .compact()
                                    .icon(Icon::Globe)
                                    .on_click(cx.listener(|this, _, _, cx| {
                                        this.open_home_page(cx);
                                    })),
                            ),
                    )
                    .child(
                        div()
                            .text_size(px(font_size::CAPTION))
                            .text_color(tokens.text.secondary)
                            .child("邮箱和密码仅在本机加密保存。"),
                    )
                    .child(
                        div()
                            .flex()
                            .flex_col()
                            .gap(px(6.0))
                            .child(
                                div()
                                    .text_size(px(font_size::LABEL))
                                    .text_color(tokens.text.secondary)
                                    .child("邮箱"),
                            )
                            .child(
                                TextField::new("ParserAccountEmail", &self.email_input)
                                    .prefix(Icon::User),
                            ),
                    )
                    .child(
                        div()
                            .flex()
                            .flex_col()
                            .gap(px(6.0))
                            .child(
                                div()
                                    .text_size(px(font_size::LABEL))
                                    .text_color(tokens.text.secondary)
                                    .child("密码"),
                            )
                            .child(
                                div()
                                    .flex()
                                    .flex_row()
                                    .items_center()
                                    .gap(px(space::SM))
                                    .child(
                                        div().flex_1().child(
                                            TextField::new(
                                                "ParserAccountPassword",
                                                &self.password_input,
                                            )
                                            .prefix(Icon::Lock),
                                        ),
                                    )
                                    .child(
                                        IconButton::new(
                                            "ParserAccountPasswordToggle",
                                            if masked { Icon::Eye } else { Icon::EyeOff },
                                            if masked {
                                                "显示密码"
                                            } else {
                                                "隐藏密码"
                                            },
                                        )
                                        .ghost()
                                        .on_click(
                                            cx.listener(|this, _, window, cx| {
                                                this.toggle_password_mask(window, cx);
                                            }),
                                        ),
                                    ),
                            ),
                    )
                    .when_some(saved, |el, email| {
                        el.child(
                            div()
                                .text_size(px(font_size::CAPTION))
                                .text_color(tokens.text.secondary)
                                .child(format!("当前已保存账号：{email}")),
                        )
                    })
                    .child(
                        div()
                            .id("ParserAccountStatus")
                            .test_support()
                            .accessibility_id("ParserAccountStatus")
                            .text_size(px(font_size::CAPTION))
                            .text_color(if status_is_error {
                                tokens.status.error
                            } else {
                                tokens.text.secondary
                            })
                            .child(status),
                    )
                    .child(
                        div()
                            .flex()
                            .flex_row()
                            .flex_wrap()
                            .items_center()
                            .justify_between()
                            .gap(px(space::SM))
                            .child(
                                Button::new("ParserAccountClearCredentials", "清除已保存账号")
                                    .compact()
                                    .ghost()
                                    .disabled(is_logging_in)
                                    .on_click(cx.listener(|this, _, window, cx| {
                                        this.clear_credentials(window, cx);
                                    })),
                            )
                            .child(
                                div()
                                    .flex()
                                    .flex_row()
                                    .items_center()
                                    .gap(px(space::SM))
                                    .child(
                                        Button::new("ParserAccountCancel", "取消")
                                            .compact()
                                            .on_click(cx.listener(|this, _, _, cx| {
                                                this.close(cx);
                                            })),
                                    )
                                    .child(
                                        Button::new("ParserAccountSaveOnly", "仅保存")
                                            .compact()
                                            .disabled(is_logging_in)
                                            .on_click(cx.listener(|this, _, window, cx| {
                                                this.save_only(window, cx);
                                            })),
                                    )
                                    .child(
                                        Button::new("ParserAccountLogin", "保存并登录")
                                            .compact()
                                            .primary()
                                            .disabled(is_logging_in)
                                            .busy(is_logging_in)
                                            .on_click(cx.listener(|this, _, window, cx| {
                                                this.login(window, cx);
                                            })),
                                    ),
                            ),
                    ),
            )
            .into_any_element()
    }
}
