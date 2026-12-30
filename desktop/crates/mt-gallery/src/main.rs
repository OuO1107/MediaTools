mod sections;

use gpui_kit::{AppContext as _, Bounds, WindowBounds, WindowOptions, px, size};
use mt_ui::Scheme;
use sections::GalleryView;

fn parse_initial_scheme() -> Scheme {
    let mut args = std::env::args().skip(1);
    while let Some(arg) = args.next() {
        if arg == "--theme"
            && let Some(val) = args.next()
        {
            return match val.to_ascii_lowercase().as_str() {
                "dark" => Scheme::Dark,
                "high-contrast" | "hc" => Scheme::HighContrast,
                _ => Scheme::Light,
            };
        }
    }
    Scheme::Light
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

fn should_focus_ime() -> bool {
    std::env::args().any(|a| a == "--focus-ime")
}

fn main() {
    let initial_scheme = parse_initial_scheme();
    let focus_ime = should_focus_ime();
    let win_w = parse_cli_f32("--width", 1180.0);
    let win_h = parse_cli_f32("--height", 820.0);
    gpui_kit::application()
        .with_assets(gpui_kit::assets::AllAssets)
        .run(move |cx| {
            mt_ui::init(cx);
            let options = WindowOptions {
                window_bounds: Some(WindowBounds::Windowed(Bounds::centered(
                    None,
                    size(px(win_w), px(win_h)),
                    cx,
                ))),
                ..Default::default()
            };
            cx.spawn(async move |cx| {
                let opened = cx
                    .update(|cx| {
                        gpui_kit::open_window(options, cx, move |window, cx| {
                            cx.new(|cx| GalleryView::new(initial_scheme, window, cx))
                        })
                    })
                    .await;
                if let Ok((handle, view)) = opened {
                    let _ = handle.update(cx, |_, window, cx| {
                        window.set_window_title("MediaTools · mt-gallery");
                        window.activate_window();
                        if focus_ime {
                            view.update(cx, |v, cx| v.focus_ime_input(window, cx));
                        }
                    });
                }
            })
            .detach();
        });
}
