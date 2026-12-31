use gpui_kit::{
    AppContext as _, Bounds, Focusable as _, QuitMode, TitlebarOptions, WindowBounds,
    WindowOptions, px, size,
};
use mt_app::app_state::AppState;
use mt_app::pages::PageId;
use mt_app::shell::AppShell;
use mt_app::shell::shortcuts::bind_shell_keys;
use mt_app::shell::toast::{ToastSeverity, ToastSpec};
use mt_ui::Scheme;
use std::path::PathBuf;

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

fn parse_cli_page() -> Option<PageId> {
    let mut args = std::env::args().skip(1);
    while let Some(arg) = args.next() {
        if arg == "--page"
            && let Some(val) = args.next()
            && let Some(page) = PageId::from_key(&val)
        {
            return Some(page);
        }
    }
    None
}

fn parse_cli_path(flag: &str) -> Option<PathBuf> {
    let mut args = std::env::args().skip(1);
    while let Some(arg) = args.next() {
        if arg == flag
            && let Some(val) = args.next()
        {
            return Some(PathBuf::from(val));
        }
    }
    None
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
    let cli_page = parse_cli_page();
    let explicit_dll = parse_cli_path("--backend-dll");
    let open_sidebar = std::env::args().any(|a| a == "--sidebar");
    let open_palette = std::env::args().any(|a| a == "--palette");
    let demo_toast = std::env::args().any(|a| a == "--demo-toast");
    let win_w = parse_cli_f32("--width", 1220.0);
    let win_h = parse_cli_f32("--height", 820.0);

    gpui_kit::application()
        .with_assets(gpui_kit::assets::AllAssets)
        .run(move |cx| {
            mt_ui::init(cx);
            bind_shell_keys(cx);
            cx.set_quit_mode(QuitMode::Explicit);

            #[cfg(windows)]
            let mut state = AppState::new_native(explicit_dll.as_deref());
            #[cfg(not(windows))]
            let mut state = {
                let _ = explicit_dll;
                AppState::new_default()
            };

            let saved_doc = state.settings.snapshot();
            let ui_font = saved_doc.ui_font_family();
            let initial_page = cli_page
                .or_else(|| PageId::from_key(&saved_doc.last_page()))
                .unwrap_or(PageId::Home);
            let backend_err = state.backend_load_error.clone();

            if let Some(scheme) = cli_scheme {
                state.theme_mode = match scheme {
                    Scheme::Dark => "Dark".to_string(),
                    Scheme::Light => "Light".to_string(),
                    Scheme::HighContrast => "System".to_string(),
                };
                state.preferred_scheme = scheme;
            }
            cx.set_global(state);
            AppState::apply_appearance(cx);
            mt_ui::apply_ui_font(&ui_font, cx);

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
                            if let Some(err) = backend_err {
                                s.push_toast(ToastSpec::new(err, ToastSeverity::Warning), cx);
                            } else if demo_toast {
                                s.push_toast(
                                    ToastSpec::new(
                                        "MediaTools GPUI 预览已启动",
                                        ToastSeverity::Info,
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
