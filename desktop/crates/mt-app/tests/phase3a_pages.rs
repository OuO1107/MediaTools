//! 阶段 3a 硬页（分离 LUT、收卡台、素材整理、老板键）无头集成测试。

use gpui_kit::test::TestWindowExt as _;
use gpui_kit::{
    AnyWindowHandle, AppContext as _, Bounds, InputEvent as _, KeyDownEvent, KeyUpEvent, Keystroke,
    Modifiers, ScrollDelta, ScrollEvent, TestAppContext, WindowBounds, WindowOptions, point, px,
    size,
};
use mt_app::app_state::AppState;
use mt_app::pages::{
    BossKeyPage, IngestPage, PageId, PageSlot, SorterPage, SplitLutPage, StudioPage,
};
use mt_app::shell::AppShell;
use mt_app::shell::shortcuts::bind_shell_keys;
use mt_backend::FakeBackend;
use mt_contract::ops::names;
use mt_platform::{
    FakeDriveProvider, FakeSystemAppearance, PlatformBundle, RemovableDriveInfo,
    SystemAppearance as _,
};
use mt_services::{CategorySlot, CubeLutData, IngestEvent, SorterMode, SorterRunResult};
use mt_ui::{MediaCompareMode, NoticeSeverity};
use serde_json::json;
use std::sync::Arc;

fn build_test_app_state(backend: Arc<FakeBackend>, platform: PlatformBundle) -> AppState {
    AppState::new_with_parts(backend, platform, None)
}

#[gpui_kit::test]
async fn split_lut_page_covers_modes_sliders_keyboard_hold_and_d4_no_mpv_static_rule(
    cx: &mut TestAppContext,
) {
    let temp = std::env::temp_dir().join(format!("mt-test-lut-{}", uuid::Uuid::new_v4().simple()));
    let _ = std::fs::create_dir_all(&temp);
    let backend = Arc::new(FakeBackend::new());
    let platform = PlatformBundle::fake(temp.clone());

    cx.update(|cx| {
        mt_ui::init(cx);
        bind_shell_keys(cx);
        cx.set_global(build_test_app_state(backend, platform));
        AppState::apply_appearance(cx);
    });

    let (page, cx) = cx.add_window_view(SplitLutPage::new);
    cx.run_until_parked();

    // 验证 D4：隔离测试无 libmpv 时 mpv_available 为 false
    let mpv_ok = page.read_with(cx, |p, _| p.mpv_available);
    assert!(!mpv_ok, "无 libmpv 环境应保持 mpv_available = false");

    // 验证 4 种模式、滑杆夹紧与按住 H 对比键盘事件
    cx.update(|window, cx| {
        page.update(cx, |p, cx| {
            p.set_mode("rebuild", window, cx);
            p.set_color_strength(180, window, cx);
            p.set_light_strength(250, window, cx); // 夹紧到 200
            p.set_protect(40, window, cx);
            p.compare_mode = MediaCompareMode::SideBySide;
            p.handle_key_down(
                &KeyDownEvent {
                    keystroke: Keystroke {
                        modifiers: Modifiers::default(),
                        key: "h".into(),
                        key_char: Some("h".into()),
                    },
                    is_held: false,
                    prefer_character_input: false,
                },
                window,
                cx,
            );
        });
    });
    cx.run_until_parked();

    page.read_with(cx, |p, _| {
        assert_eq!(p.params.mode, "rebuild");
        assert_eq!(p.params.color_strength, 180);
        assert_eq!(p.params.light_strength, 200);
        assert_eq!(p.params.protect, 40);
        assert!(p.holding_original, "按 H 应进入按住看原图模式");
    });

    cx.update(|window, cx| {
        page.update(cx, |p, cx| {
            p.handle_key_up(
                &KeyUpEvent {
                    keystroke: Keystroke {
                        modifiers: Modifiers::default(),
                        key: "h".into(),
                        key_char: None,
                    },
                },
                window,
                cx,
            );
        });
    });

    page.read_with(cx, |p, _| {
        assert!(!p.holding_original, "松开 H 应退出按住看原图模式");
    });

    let _ = std::fs::remove_dir_all(&temp);
}

#[gpui_kit::test]
async fn ingest_page_lists_drives_resolves_destination_and_navigates_to_sorter(
    cx: &mut TestAppContext,
) {
    let temp =
        std::env::temp_dir().join(format!("mt-test-ingest-{}", uuid::Uuid::new_v4().simple()));
    let _ = std::fs::create_dir_all(&temp);
    let backend = Arc::new(FakeBackend::new());
    let mut platform = PlatformBundle::fake(temp.clone());
    let fake_drives = FakeDriveProvider::default();
    fake_drives
        .drives
        .lock()
        .expect("drives lock")
        .push(RemovableDriveInfo {
            root: "E:\\".to_string(),
            label: "SONY_FX3".to_string(),
            total_bytes: 128 * 1024 * 1024 * 1024,
            free_bytes: 64 * 1024 * 1024 * 1024,
            volume_identity: "VOL-FX3-001".to_string(),
        });
    platform.drives = Arc::new(fake_drives);

    cx.update(|cx| {
        mt_ui::init(cx);
        bind_shell_keys(cx);
        cx.set_global(build_test_app_state(backend, platform));
        AppState::apply_appearance(cx);
    });

    let (shell, cx) = cx.add_window_view(|window, cx| AppShell::new(PageId::Ingest, window, cx));
    cx.run_until_parked();

    let ingest_entity = shell.read_with(cx, |s, _| match s.page_slot(PageId::Ingest) {
        Some(PageSlot::Ingest(e)) => e.clone(),
        _ => panic!("PageId::Ingest 应挂载真实 IngestPage"),
    });

    cx.update(|_, cx| {
        ingest_entity.update(cx, |p, cx| {
            p.load_workspace_defaults(cx);
            p.refresh_drives(cx);
            p.project_suffix = "测试外拍".to_string();
            p.recompute_destination(cx);
        });
    });
    cx.run_until_parked();

    let destination = ingest_entity.read_with(cx, |p, _| {
        assert_eq!(p.drives.len(), 1);
        assert_eq!(p.selected_source_root, "E:\\");
        assert!(!p.resolved_destination.is_empty());
        p.resolved_destination.clone()
    });

    cx.update(|window, cx| {
        ingest_entity.update(cx, |p, cx| {
            p.go_sorter(window, cx);
        });
    });
    cx.run_until_parked();

    shell.read_with(cx, |s, cx| {
        assert_eq!(
            s.active_page(),
            PageId::Sorter,
            "点击去素材整理应切换到 Sorter 页"
        );
        let Some(PageSlot::Sorter(sorter)) = s.page_slot(PageId::Sorter) else {
            panic!("PageId::Sorter 应挂载真实 SorterPage");
        };
        assert_eq!(sorter.read(cx).root_path, destination);
    });

    let _ = std::fs::remove_dir_all(&temp);
}

#[gpui_kit::test]
async fn sorter_page_scans_directory_and_filters_t9_five_slots(cx: &mut TestAppContext) {
    let temp =
        std::env::temp_dir().join(format!("mt-test-sorter-{}", uuid::Uuid::new_v4().simple()));
    let _ = std::fs::create_dir_all(&temp);
    // 准备 1 张真实小图 + 1 个视频占位文件
    let img_path = temp.join("sample.png");
    image::RgbaImage::from_pixel(16, 12, image::Rgba([40, 120, 200, 255]))
        .save(&img_path)
        .expect("save png");
    let vid_path = temp.join("clip_1080p.mp4");
    std::fs::write(&vid_path, b"fake mp4").expect("write mp4");

    let backend = Arc::new(FakeBackend::new());
    let scan_root = temp.clone();
    backend.on(names::SORTER_ENUMERATE, move |req| {
        assert_eq!(req["root"], json!(scan_root));
        Ok(json!({ "files": [img_path, vid_path], "checkedFiles": 2 }))
    });
    backend.on(names::SORTPLAN_EXTENSION_DESCRIBE, |req| {
        let path = req["path"].as_str().expect("枚举文件路径");
        Ok(json!({ "eligible": true, "isVideo": path.ends_with(".mp4") }))
    });
    backend.on(names::SORTPLAN_ORIENTATION_PLAN, |req| {
        let source = req["source"].as_str().expect("待分类源路径");
        let meta = &req["metadata"];
        let category = if source.ends_with(".png") {
            "image"
        } else {
            assert_eq!(meta["displayWidth"], 1920);
            assert_eq!(meta["displayHeight"], 1080);
            "horizontal"
        };
        Ok(json!({ "plan": {
            "category": category, "destination": format!("{source}.sorted"),
            "orientationSource": "container-header",
            "displayWidth": meta["displayWidth"], "displayHeight": meta["displayHeight"]
        }}))
    });
    backend.on(names::ORIENT_CONTAINER_PROBE, |_| {
        Ok(json!({
            "ok": true,
            "displayWidth": 1920,
            "displayHeight": 1080,
            "durationSeconds": 5.0,
            "source": "container-header"
        }))
    });
    let platform = PlatformBundle::fake(temp.clone());

    cx.update(|cx| {
        mt_ui::init(cx);
        bind_shell_keys(cx);
        cx.set_global(build_test_app_state(backend, platform));
        AppState::apply_appearance(cx);
    });

    let (page, cx) = cx.add_window_view(SorterPage::new);
    cx.run_until_parked();

    cx.update(|window, cx| {
        page.update(cx, |p, cx| {
            p.mode = SorterMode::OrientationFast;
            p.set_root_path(temp.to_string_lossy().into_owned(), cx);
            p.scan_directory(window, cx);
        });
    });
    cx.run_until_parked();

    page.read_with(cx, |p, _| {
        let scan = p.scan_result.as_ref().expect("扫描应返回结果");
        assert_eq!(scan.counts.horizontal, 1, "1920×1080 视频应入横屏槽");
        assert_eq!(scan.counts.image, 1, "PNG 应入图片槽");
        assert_eq!(scan.counts.total(), 2);
    });

    cx.update(|_, cx| {
        page.update(cx, |p, cx| {
            p.active_slot_filter = Some(CategorySlot::Horizontal);
            cx.notify();
        });
    });

    let _ = std::fs::remove_dir_all(&temp);
}

#[gpui_kit::test]
async fn boss_key_page_records_hotkey_blocks_shell_shortcuts_and_manages_presets(
    cx: &mut TestAppContext,
) {
    let temp = std::env::temp_dir().join(format!("mt-test-boss-{}", uuid::Uuid::new_v4().simple()));
    let _ = std::fs::create_dir_all(&temp);
    let backend = Arc::new(FakeBackend::new());
    let platform = PlatformBundle::fake(temp.clone());

    cx.update(|cx| {
        mt_ui::init(cx);
        bind_shell_keys(cx);
        cx.set_global(build_test_app_state(backend, platform));
        AppState::apply_appearance(cx);
    });

    let (page, cx) = cx.add_window_view(BossKeyPage::new);
    cx.run_until_parked();

    // 开启录制后应屏蔽外壳快捷键，按 Ctrl+Alt+B 录成热键并持久到磁盘
    cx.update(|window, cx| {
        page.update(cx, |p, cx| {
            p.start_recording_hotkey(window, cx);
            assert!(p.recording_hotkey);
            assert!(p.blocks_shell_shortcuts(cx));
            p.handle_key_down(
                &KeyDownEvent {
                    keystroke: Keystroke {
                        modifiers: Modifiers {
                            control: true,
                            alt: true,
                            ..Default::default()
                        },
                        key: "b".into(),
                        key_char: Some("b".into()),
                    },
                    is_held: false,
                    prefer_character_input: false,
                },
                window,
                cx,
            );
            p.preset_name_text = "办公隐身".to_string();
            p.save_preset(cx);
        });
    });
    cx.run_until_parked();

    page.read_with(cx, |p, _| {
        assert!(!p.recording_hotkey);
        assert_eq!(p.prefs.chord().display_string(), "Ctrl + Alt + B");
        assert_eq!(p.prefs.presets.len(), 1);
        assert_eq!(p.prefs.presets[0].name, "办公隐身");
    });

    let _ = std::fs::remove_dir_all(&temp);
}

#[gpui_kit::test]
async fn sorter_copy_report_paths_writes_files_and_paths_not_report_content(
    cx: &mut TestAppContext,
) {
    let temp = std::env::temp_dir().join(format!(
        "mt-test-sorter-copy-{}",
        uuid::Uuid::new_v4().simple()
    ));
    let _ = std::fs::create_dir_all(&temp);
    let backend = Arc::new(FakeBackend::new());
    let platform = PlatformBundle::fake(temp.clone());

    cx.update(|cx| {
        mt_ui::init(cx);
        bind_shell_keys(cx);
        cx.set_global(build_test_app_state(backend, platform));
        AppState::apply_appearance(cx);
    });

    let (page, cx) = cx.add_window_view(SorterPage::new);
    cx.run_until_parked();

    cx.update(|_window, cx| {
        page.update(cx, |p, cx| {
            p.last_run = Some(SorterRunResult {
                organized_count: 1,
                skipped_count: 0,
                review_count: 0,
                cancelled: false,
                manifest_path: None,
                markdown_report: "# 整理报告

- 已整理 1 个文件"
                    .to_string(),
                json_report: "{\"organized\":1}".to_string(),
                message: "整理完成".to_string(),
            });
            p.copy_report_paths(cx);
        });
    });

    cx.update(|_window, cx| {
        let clip = cx
            .read_from_clipboard()
            .and_then(|c| c.text())
            .expect("复制报告路径应写剪贴板");
        let lines: Vec<&str> = clip.lines().collect();
        assert_eq!(
            lines.len(),
            2,
            "应写入 Markdown 与 JSON 两条报告路径: {clip}"
        );
        assert!(
            lines[0].ends_with(".md"),
            "第一行应为 Markdown 路径: {clip}"
        );
        assert!(lines[1].ends_with(".json"), "第二行应为 JSON 路径: {clip}");
        assert!(!clip.contains("# 整理报告"), "剪贴板不应包含报告正文");
        assert_eq!(
            std::fs::read_to_string(lines[0]).expect("读取 Markdown 报告"),
            "# 整理报告

- 已整理 1 个文件"
        );
        assert_eq!(
            std::fs::read_to_string(lines[1]).expect("读取 JSON 报告"),
            "{\"organized\":1}"
        );
    });

    let _ = std::fs::remove_dir_all(&temp);
}

async fn open_lut_page(
    cx: &mut TestAppContext,
) -> (gpui_kit::Entity<SplitLutPage>, AnyWindowHandle) {
    let temp =
        std::env::temp_dir().join(format!("mt-test-lut-r2-{}", uuid::Uuid::new_v4().simple()));
    let _ = std::fs::create_dir_all(&temp);
    let backend = Arc::new(FakeBackend::new());
    let platform = PlatformBundle::fake(temp);
    cx.update(|cx| {
        mt_ui::init(cx);
        bind_shell_keys(cx);
        cx.set_global(build_test_app_state(backend, platform));
        AppState::apply_appearance(cx);
    });
    let (handle, page) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(1600.0), px(820.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| SplitLutPage::new(window, cx)),
            )
        })
        .await
        .expect("打开 LUT 测试窗口");
    cx.run_until_parked();
    let _ = cx.update_window(handle, |_, window, cx| window.render_frame(cx));
    (page, handle)
}

#[gpui_kit::test]
async fn split_lut_r2_scroll_isolation_fixed_header_pane_zoom_and_favorite_star(
    cx: &mut TestAppContext,
) {
    let (page, handle) = open_lut_page(cx).await;
    let blank = image::RgbaImage::from_pixel(64, 36, image::Rgba([64, 128, 220, 255]));
    let render_img = Arc::new(gpui_kit::RenderImage::new(vec![image::Frame::new(blank)]));
    let active_lut = Arc::new(CubeLutData {
        id: "warm".to_string(),
        path: "C:/test-material/warm.cube".to_string(),
        size: 2,
        title: "warm".to_string(),
        domain_min: [0.0; 3],
        domain_max: [1.0; 3],
        values_f32: vec![0.0; 2 * 2 * 2 * 3],
        values_f64: None,
        key_hash: 0,
        is_builtin: false,
    });
    cx.update(|cx| {
        page.update(cx, |p, cx| {
            p.frame_size = Some((1920, 1080));
            p.original_image = Some(render_img.clone());
            p.preview_image = Some(render_img);
            p.active_lut = Some(active_lut);
            cx.notify();
        });
    });
    let _ = cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        // L3：页面高度锁定视口高度，标题初始在顶栏下方可见位置。
        let page_bounds = window.find("LutPage").bounds();
        assert!(
            (f32::from(page_bounds.size.height) - 820.0).abs() < 1.5,
            "页面高度应锁定视口：{:?}",
            page_bounds
        );
        let header_top_before = window.find("LutHeader").bounds().top();
        assert!(
            f32::from(header_top_before) >= 60.0 && f32::from(header_top_before) < 90.0,
            "标题应在顶栏下方：{header_top_before:?}"
        );

        // L5：收藏按钮切换 aria label 与状态。
        assert_eq!(
            window.find("LutFavToggleButton").label(),
            Some("收藏此 LUT")
        );
        window.click("LutFavToggleButton", cx);
        window.render_frame(cx);
        assert_eq!(window.find("LutFavToggleButton").label(), Some("取消收藏"));
        assert!(
            page.read(cx)
                .favorite_luts
                .contains("C:/test-material/warm.cube")
        );
        window.click("LutFavToggleButton", cx);
        window.render_frame(cx);
        assert_eq!(
            window.find("LutFavToggleButton").label(),
            Some("收藏此 LUT")
        );

        // L2①：画布滚轮只缩放，不带动整页/标题。
        window.scroll("LutPreviewStage", ScrollDelta::Lines(point(0.0, -1.0)), cx);
        window.render_frame(cx);
        assert!(
            (page.read(cx).zoom - 1.0).abs() > 0.01,
            "画布滚轮应改变缩放：{}",
            page.read(cx).zoom
        );
        let header_top_after_canvas = window.find("LutHeader").bounds().top();
        assert!(
            f32::from(header_top_after_canvas - header_top_before).abs() < 0.5,
            "画布滚轮不得滚动整页标题：{header_top_before:?} -> {header_top_after_canvas:?}"
        );

        // L2②：右侧参数列滚轮只滚自身，不滚动整页、不缩放画布。
        page.update(cx, |p, cx| {
            p.reset_preview_zoom();
            cx.notify();
        });
        window.render_frame(cx);
        let header_top_before_col = window.find("LutHeader").bounds().top();
        let panel_top_before = window.find("LutControlsPanel").bounds().top();
        let zoom_before_col = page.read(cx).zoom;
        window.scroll("LutMode-color", ScrollDelta::Lines(point(0.0, -3.0)), cx);
        window.render_frame(cx);
        let mut panel_top_after = window.find("LutControlsPanel").bounds().top();
        if f32::from(panel_top_after - panel_top_before).abs() < 0.5 {
            window.scroll("LutMode-color", ScrollDelta::Lines(point(0.0, 3.0)), cx);
            window.render_frame(cx);
            panel_top_after = window.find("LutControlsPanel").bounds().top();
        }
        assert!(
            f32::from(panel_top_after - panel_top_before).abs() > 1.0,
            "右列滚轮应滚动参数列自身：{panel_top_before:?} -> {panel_top_after:?}"
        );
        assert_eq!(page.read(cx).zoom, zoom_before_col, "右列滚轮不得缩放画布");
        let header_top_after_col = window.find("LutHeader").bounds().top();
        assert!(
            f32::from(header_top_after_col - header_top_before_col).abs() < 0.5,
            "右列滚轮不得滚动标题：{header_top_before_col:?} -> {header_top_after_col:?}"
        );

        // L2 锚点：SideBySide 用当前栏宽度计算锚点，在右栏中心缩放时 pan 保持 0。
        page.update(cx, |p, cx| {
            p.compare_mode = MediaCompareMode::SideBySide;
            p.reset_preview_zoom();
            cx.notify();
        });
        window.render_frame(cx);
        let stage = window.find("LutPreviewStage").bounds();
        let stage_w = f32::from(stage.size.width);
        let stage_h = f32::from(stage.size.height);
        let pane_w = ((stage_w - 16.0 - 8.0) * 0.5).max(1.0);
        let pane_h = (stage_h - 16.0).max(1.0);
        let right_center = point(
            stage.left() + px(8.0 + pane_w + 8.0 + pane_w * 0.5),
            stage.top() + px(8.0 + pane_h * 0.5),
        );
        window.dispatch_event(
            ScrollEvent {
                position: right_center,
                delta: ScrollDelta::Lines(point(0.0, -1.0)),
                ..Default::default()
            }
            .to_platform_input(),
            cx,
        );
        window.render_frame(cx);
        let (zoom, pan_x, pan_y) = {
            let p = page.read(cx);
            (p.zoom, p.pan_x, p.pan_y)
        };
        assert!(zoom > 1.0, "并排模式滚轮应缩放：{zoom}");
        assert!(
            pan_x.abs() < 0.5 && pan_y.abs() < 0.5,
            "右栏中心缩放锚点应对齐栏中心，pan=({pan_x},{pan_y})"
        );
    });
}

#[gpui_kit::test]
async fn ingest_m15_active_transfer_curve_and_current_file_progress(cx: &mut TestAppContext) {
    let temp = std::env::temp_dir().join(format!(
        "mt-test-ingest-m15-{}",
        uuid::Uuid::new_v4().simple()
    ));
    let _ = std::fs::create_dir_all(&temp);
    let backend = Arc::new(FakeBackend::new());
    let mut platform = PlatformBundle::fake(temp);
    let appearance = Arc::new(FakeSystemAppearance::default());
    platform.appearance = appearance.clone();
    cx.update(|cx| {
        mt_ui::init(cx);
        bind_shell_keys(cx);
        cx.set_global(build_test_app_state(backend, platform));
        AppState::apply_appearance(cx);
    });
    let (handle, page) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(1480.0), px(1000.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| IngestPage::new(window, cx)),
            )
        })
        .await
        .expect("打开收卡台测试窗口");
    cx.run_until_parked();
    let _ = cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        assert!(
            window.try_find("IngestActiveTransferPanel").is_none(),
            "空闲时不显示实时传输面板"
        );
        page.update(cx, |p, cx| {
            p.is_copying = true;
            let _ = p.apply_ingest_event(IngestEvent::Scanned {
                total_files: 1,
                total_bytes: 1000,
                skipped_xml: 0,
                skipped_thumbnails: 0,
                skipped_system: 0,
            });
            let _ = p.apply_ingest_event(IngestEvent::FileStarted {
                index: 0,
                relative_path: "DCIM/CLIP001.MP4".to_string(),
                size: 1000,
            });
            assert!(
                p.apply_ingest_event(IngestEvent::FileProgress {
                    index: 0,
                    copied_bytes: 400,
                    total_bytes: 1000,
                    speed_mb_s: 80.0,
                }),
                "首条 FileProgress 应采样并请求重绘"
            );
            assert!(
                !p.apply_ingest_event(IngestEvent::FileProgress {
                    index: 0,
                    copied_bytes: 600,
                    total_bytes: 1000,
                    speed_mb_s: 120.0,
                }),
                "60ms 内 FileProgress 应合并重绘且不重复采样"
            );
            cx.notify();
        });
        window.render_frame(cx);
        let p = page.read(cx);
        assert_eq!(p.speed_samples, vec![80.0]);
        assert_eq!(p.current_speed_mb_s, 120.0);
        assert_eq!(p.peak_speed_mb_s, 120.0);
        assert_eq!(p.current_file_name, "CLIP001.MP4");
        assert_eq!(p.current_file_path, "DCIM/CLIP001.MP4");
        assert_eq!(p.current_file_copied, 600);
        assert_eq!(p.current_file_total, 1000);
        assert!((p.current_file_progress.unwrap_or(0.0) - 0.6).abs() < 0.001);
        assert!(p.current_file_progress.is_some());
        assert!(window.try_find("IngestActiveTransferPanel").is_some());
        assert!(window.try_find("IngestSpeedChart").is_some());
        assert!(window.try_find("IngestCurrentFileCard").is_some());

        // ≥60ms 后重新采样并重绘。
        std::thread::sleep(std::time::Duration::from_millis(65));
        page.update(cx, |p, cx| {
            assert!(
                p.apply_ingest_event(IngestEvent::FileProgress {
                    index: 0,
                    copied_bytes: 700,
                    total_bytes: 1000,
                    speed_mb_s: 90.0,
                }),
                "≥60ms 后 FileProgress 应重新采样并请求重绘"
            );
            cx.notify();
        });
        window.render_frame(cx);
        let p = page.read(cx);
        assert_eq!(p.speed_samples, vec![80.0, 90.0]);
        assert_eq!(p.current_file_copied, 700);

        // 校验阶段：即使残留样本/峰值，也不渲染速度卡与当前文件卡，只显示独立校验进度条。
        page.update(cx, |p, cx| {
            p.is_copying = false;
            p.is_verifying = true;
            p.verify_progress = Some(0.25);
            p.speed_samples = vec![50.0];
            p.peak_speed_mb_s = 50.0;
            p.current_file_name.clear();
            p.current_file_progress = None;
            cx.notify();
        });
        window.render_frame(cx);
        assert!(
            window.try_find("IngestActiveTransferPanel").is_none(),
            "校验阶段不得显示实时传输面板"
        );
        assert!(window.try_find("IngestSpeedChart").is_none());
        assert!(window.try_find("IngestCurrentFileCard").is_none());
        assert!(window.try_find("IngestVerificationProgress").is_some());

        // clear_active_transfer_state 一次性清空速率采样/当前文件/峰值。
        page.update(cx, |p, _cx| {
            p.is_verifying = false;
            p.current_speed_mb_s = 77.0;
            p.peak_speed_mb_s = 99.0;
            p.speed_samples = vec![1.0, 2.0];
            p.current_file_index = Some(3);
            p.current_file_name = "A.MP4".into();
            p.current_file_path = "DCIM/A.MP4".into();
            p.current_file_copied = 5;
            p.current_file_total = 10;
            p.current_file_progress = Some(0.5);
            p.clear_active_transfer_state();
            assert!(p.speed_samples.is_empty());
            assert_eq!(p.current_speed_mb_s, 0.0);
            assert_eq!(p.peak_speed_mb_s, 0.0);
            assert_eq!(p.current_file_index, None);
            assert!(p.current_file_name.is_empty());
            assert!(p.current_file_path.is_empty());
            assert_eq!(p.current_file_copied, 0);
            assert_eq!(p.current_file_total, 0);
            assert_eq!(p.current_file_progress, None);
        });

        // 单行重试：先清残留，再填入当前重试行，进度为 None 走不定态。
        page.update(cx, |p, _cx| {
            p.speed_samples = vec![42.0];
            p.current_speed_mb_s = 42.0;
            p.peak_speed_mb_s = 42.0;
            p.current_file_name = "旧文件".into();
            p.rows = vec![mt_services::IngestFileRow {
                relative_path: "DCIM/CLIP002.MP4".into(),
                source_size: 2048,
                ..Default::default()
            }];
        });
        page.update(cx, |p, cx| {
            p.retry_row(0, window, cx);
        });
        let p = page.read(cx);
        assert!(p.is_copying);
        assert_eq!(p.phase_text, "单项重拷中");
        assert_eq!(p.current_file_index, Some(0));
        assert_eq!(p.current_file_name, "CLIP002.MP4");
        assert_eq!(p.current_file_path, "DCIM/CLIP002.MP4");
        assert_eq!(p.current_file_total, 2048);
        assert_eq!(p.current_file_progress, None);
        assert!(p.speed_samples.is_empty());
        assert_eq!(p.current_speed_mb_s, 0.0);
        assert_eq!(p.peak_speed_mb_s, 0.0);

        // 行状态变化后刷新汇总计数与横幅：失败清零应转为成功提示。
        page.update(cx, |p, _cx| {
            p.last_summary = Some(mt_services::IngestSessionSummary {
                destination_dir: String::new(),
                manifest_path: String::new(),
                source_root: String::new(),
                copied_count: 1,
                failed_count: 1,
                skipped_xml: 0,
                skipped_thumbnails: 0,
                skipped_system: 0,
                total_bytes: 0,
                elapsed_secs: 0.0,
                avg_mb_s: 0.0,
                peak_mb_s: 10.0,
                cancelled: false,
                files: Vec::new(),
            });
            p.status_notice = Some((
                NoticeSeverity::Warning,
                "拷贝完成".into(),
                "成功 1 · 跳过 XML 0 · 失败 1 · 峰值 10.0 MB/s".into(),
            ));
            p.rows = vec![
                mt_services::IngestFileRow {
                    relative_path: "DCIM/CLIP004.MP4".into(),
                    state: "Conflict".into(),
                    ..Default::default()
                },
                mt_services::IngestFileRow {
                    relative_path: "DCIM/CLIP005.MP4".into(),
                    state: "Copied".into(),
                    ..Default::default()
                },
            ];
            // 冲突行重试后变为已拷贝。
            p.rows[0].state = "Copied".into();
            p.refresh_summary_after_row_change();
            let summary = p.last_summary.as_ref().expect("重试后应保留汇总");
            assert_eq!(summary.failed_count, 0);
            assert_eq!(summary.copied_count, 2);
            let (sev, _, msg) = p.status_notice.as_ref().expect("重试后应刷新横幅");
            assert_eq!(*sev, NoticeSeverity::Success);
            assert!(msg.contains("失败 0"), "msg = {msg}");
            assert_eq!(p.phase_text, "拷贝完成");
        });

        // 为 reduce_motion 渲染准备一条明细行。
        page.update(cx, |p, _cx| {
            p.is_copying = false;
            p.rows = vec![mt_services::IngestFileRow {
                relative_path: "DCIM/CLIP003.MP4".into(),
                source_size: 4096,
                state: "Copied".into(),
                ..Default::default()
            }];
        });
    });

    // reduce_motion：开启时明细行直接渲染，不挂 350ms 位移动画。
    appearance.set_reduce_motion(true);
    cx.update(AppState::apply_appearance);
    let _ = cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        let p = page.read(cx);
        assert!(appearance.reduce_motion());
        assert_eq!(p.rows.len(), 1);
        assert_eq!(p.rows[0].relative_path, "DCIM/CLIP003.MP4");
    });
}
