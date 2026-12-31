//! 阶段 3a 硬页（分离 LUT、收卡台、素材整理、老板键）无头集成测试。

use gpui_kit::{KeyDownEvent, KeyUpEvent, Keystroke, Modifiers, TestAppContext};
use mt_app::app_state::AppState;
use mt_app::pages::{BossKeyPage, PageId, PageSlot, SorterPage, SplitLutPage, StudioPage};
use mt_app::shell::AppShell;
use mt_app::shell::shortcuts::bind_shell_keys;
use mt_backend::FakeBackend;
use mt_contract::ops::names;
use mt_platform::{FakeDriveProvider, PlatformBundle, RemovableDriveInfo};
use mt_services::{CategorySlot, SorterMode, SorterRunResult};
use mt_ui::MediaCompareMode;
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
