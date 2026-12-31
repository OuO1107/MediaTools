use gpui_kit::{
    AppContext as _, Bounds, Focusable as _, QuitMode, TitlebarOptions, WindowBounds,
    WindowOptions, px, size,
};
use mt_app::app_state::AppState;
use mt_app::pages::PageId;
use mt_app::shell::AppShell;
use mt_app::shell::shortcuts::bind_shell_keys;
use mt_app::shell::toast::{ToastSeverity, ToastSpec};
use mt_platform::{
    SingleInstanceGuard, SingleInstanceStatus, TrayCommand, TrayController,
    find_current_process_main_hwnd, hide_window_to_tray, show_window_from_tray,
};
use mt_ui::Scheme;
use std::path::PathBuf;
use std::sync::atomic::Ordering;

enum ShellSignal {
    ShowWindow,
    ExitApp,
}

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
    let is_startup_launch = std::env::args().any(|a| a == "--startup");
    let no_tray_flag = std::env::args().any(|a| a == "--no-tray" || a == "--allow-multiple")
        || cli_scheme.is_some()
        || cli_page.is_some()
        || demo_toast;
    let win_w = parse_cli_f32("--width", 1220.0);
    let win_h = parse_cli_f32("--height", 820.0);

    let exe_path =
        std::env::current_exe().unwrap_or_else(|_| PathBuf::from("MediaTools.WinUI.exe"));
    let install_dir = exe_path
        .parent()
        .map(std::path::Path::to_path_buf)
        .unwrap_or_else(|| PathBuf::from("."));

    let (sig_tx, sig_rx) = smol::channel::unbounded::<ShellSignal>();
    let tx_act = sig_tx.clone();
    let tx_inst = sig_tx.clone();

    let (inst_status, _single_instance_guard) = SingleInstanceGuard::acquire(
        &install_dir,
        no_tray_flag,
        move || {
            let _ = tx_act.try_send(ShellSignal::ShowWindow);
        },
        move || {
            let _ = tx_inst.try_send(ShellSignal::ExitApp);
        },
    );

    if matches!(inst_status, SingleInstanceStatus::SecondaryActivated) {
        return;
    }
    let winui_conflict_msg = match inst_status {
        SingleInstanceStatus::WinUiConflict { pids } => Some(format!(
            "检测到旧版 WinUI MediaTools 正在运行（PID：{pids:?}），为避免并发写坏 settings.json，建议先退出旧版。"
        )),
        _ => None,
    };

    let tray_controller = if !no_tray_flag {
        let tx_tray = sig_tx;
        Some(TrayController::start(&exe_path, move |cmd| match cmd {
            TrayCommand::ShowWindow => {
                let _ = tx_tray.try_send(ShellSignal::ShowWindow);
            }
            TrayCommand::ExitApp => {
                let _ = tx_tray.try_send(ShellSignal::ExitApp);
            }
        }))
    } else {
        None
    };

    gpui_kit::application()
        .with_assets(gpui_kit::assets::AllAssets)
        .run(move |cx| {
            // 托盘控制器需在应用生命周期内存活
            let _tray_keepalive = tray_controller;
            let tray_ready = _tray_keepalive.is_some();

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

            state.tray_available.store(tray_ready, Ordering::Release);

            let saved_doc = state.settings.snapshot();
            let ui_font = saved_doc.ui_font_family();
            let initial_page = cli_page
                .or_else(|| PageId::from_key(&saved_doc.last_page()))
                .unwrap_or(PageId::Home);
            let start_hidden_to_tray =
                is_startup_launch && saved_doc.start_minimized() && tray_ready;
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
                        if !start_hidden_to_tray {
                            window.activate_window();
                            let fh = shell.focus_handle(cx);
                            window.focus(&fh, cx);
                        }
                        let hwnd = find_current_process_main_hwnd();
                        if hwnd != 0 {
                            cx.global::<AppState>()
                                .main_hwnd
                                .store(hwnd, Ordering::Release);
                            if start_hidden_to_tray {
                                hide_window_to_tray(hwnd);
                            }
                        }
                        shell.update(cx, |s, cx| {
                            if open_sidebar {
                                s.toggle_sidebar(cx);
                            }
                            if open_palette {
                                s.open_palette(window, cx);
                            }
                            if let Some(conflict) = winui_conflict_msg {
                                s.push_toast(ToastSpec::new(conflict, ToastSeverity::Warning), cx);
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

                    // 监听托盘菜单、单实例二次唤醒与安装器退出信号
                    while let Ok(sig) = sig_rx.recv().await {
                        match sig {
                            ShellSignal::ShowWindow => {
                                let _ = handle.update(cx, |_, window, cx| {
                                    let hwnd =
                                        cx.global::<AppState>().main_hwnd.load(Ordering::Acquire);
                                    if hwnd != 0 {
                                        show_window_from_tray(hwnd);
                                    }
                                    window.activate_window();
                                });
                            }
                            ShellSignal::ExitApp => {
                                cx.update(|cx| {
                                    shell.update(cx, |s, cx| s.begin_graceful_exit(cx));
                                });
                                break;
                            }
                        }
                    }
                }
            })
            .detach();
        });
}
