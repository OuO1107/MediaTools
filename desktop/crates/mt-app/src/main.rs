use gpui_kit::{
    AppContext as _, Bounds, Focusable as _, QuitMode, TitlebarOptions, WindowBounds,
    WindowOptions, px, size,
};
use mt_app::app_state::AppState;
use mt_app::pages::PageId;
use mt_app::shell::AppShell;
use mt_app::shell::shortcuts::bind_shell_keys;
use mt_ui::Scheme;

fn parse_cli_scheme() -> Option<Scheme> {
    let mut args = std::env::args().skip(1);
    while let Some(arg) = args.next() {
        if arg == "--theme"
            && let Some(val) = args.next()
        {
            return match val.to_ascii_lowercase().as_str() {
                "dark" => Some(Scheme::Dark),
                "high-contrast" | "hc" => Some(Scheme::HighContrast),
                _ => Some(Scheme::Light),
            };
        }
    }
    None
}

fn parse_cli_page() -> PageId {
    let mut args = std::env::args().skip(1);
    while let Some(arg) = args.next() {
        if arg == "--page"
            && let Some(val) = args.next()
            && let Some(page) = PageId::from_key(&val)
        {
            return page;
        }
    }
    PageId::Home
}

fn parse_cli_f32(flag: &str, default: f32) -> f32 {
    let mut args = std::env::args().skip(1);
    while let Some(arg) = args.next() {
        if arg == flag
            && let Some(val) = args.next()
            && let Ok(v) = val.parse::<f32>()
        {
            return v;
        }
    }
    default
}

fn main() {
    let cli_scheme = parse_cli_scheme();
    let initial_page = parse_cli_page();
    let open_sidebar = std::env::args().any(|a| a == "--sidebar");
    let open_palette = std::env::args().any(|a| a == "--palette");
    let demo_toast = std::env::args().any(|a| a == "--demo-toast");
    let win_w = parse_cli_f32("--width", 1180.0);
    let win_h = parse_cli_f32("--height", 800.0);

    gpui_kit::application()
        .with_assets(gpui_kit::assets::AllAssets)
        .run(move |cx| {
            mt_ui::init(cx);
            bind_shell_keys(cx);
            cx.set_quit_mode(QuitMode::Explicit);

            let mut state = AppState::new_default();
            if let Some(scheme) = cli_scheme {
                state.preferred_scheme = scheme;
            }
            cx.set_global(state);
            AppState::apply_appearance(cx);

            // T12 定版：不限制最小窗口尺寸（window_min_size 保持 None）
            let options = WindowOptions {
                window_bounds: Some(WindowBounds::Windowed(Bounds::centered(
                    None,
                    size(px(win_w), px(win_h)),
                    cx,
                ))),
                titlebar: Some(TitlebarOptions {
                    title: Some("MediaTools".into()),
                    appears_transparent: true,
                    ..Default::default()
                }),
                app_owns_titlebar_drag: true,
                ..Default::default()
            };

            cx.spawn(async move |cx| {
                let opened = cx
                    .update(|cx| {
                        gpui_kit::open_window(options, cx, move |window, cx| {
                            cx.new(|cx| AppShell::new(initial_page, window, cx))
                        })
                    })
                    .await;
                if let Ok((handle, shell)) = opened {
                    let _ = handle.update(cx, |_, window, cx| {
                        window.set_window_title("MediaTools");
                        window.activate_window();
                        let fh = shell.focus_handle(cx);
                        window.focus(&fh, cx);
                        shell.update(cx, |s, cx| {
                            if open_sidebar {
                                s.toggle_sidebar(cx);
                            }
                            if open_palette {
                                s.open_palette(window, cx);
                            }
                            if demo_toast {
                                s.push_toast(
                                    mt_app::shell::toast::ToastSpec::new(
                                        "阶段 1 外壳启动完成",
                                        mt_app::shell::toast::ToastSeverity::Info,
                                    ),
                                    cx,
                                );
                            }
                        });
                    });
                }
            })
            .detach();
        });
}
