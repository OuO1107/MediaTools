#![allow(clippy::unwrap_used)]

use gpui_kit::test::{TestQueryExt as _, TestWindowExt as _};
use gpui_kit::{
    App, AppContext as _, Bounds, TestAppContext, WindowBounds, WindowOptions, px, size,
};
use mt_app::app_state::AppState;
use mt_app::pages::watermark::{NameModalMode, WatermarkModal, WatermarkPage};
use mt_app::shell::shortcuts::bind_shell_keys;
use mt_backend::FakeBackend;
use mt_contract::ops::names;
use mt_platform::PlatformBundle;
use serde_json::json;
use std::path::{Path, PathBuf};
use std::sync::Arc;

fn init_app_with(backend: Arc<FakeBackend>, root: PathBuf, cx: &mut App) {
    mt_ui::init(cx);
    bind_shell_keys(cx);
    let platform = PlatformBundle::fake(root);
    cx.set_global(AppState::new_with_parts(backend, platform, None));
    AppState::apply_appearance(cx);
}

fn fresh_dir(tag: &str) -> PathBuf {
    let d = std::env::temp_dir().join(format!(
        "mt-watermark-{tag}-{}",
        uuid::Uuid::new_v4().simple()
    ));
    let _ = std::fs::create_dir_all(&d);
    d
}

fn write_png(path: &Path, w: u32, h: u32, color: [u8; 4]) {
    let img = image::RgbaImage::from_pixel(w, h, image::Rgba(color));
    img.save(path).expect("保存测试 PNG");
}

fn install_export_stubs(backend: &Arc<FakeBackend>, out_dir: &Path) {
    let out = out_dir.to_string_lossy().into_owned();
    backend.on(names::SETTINGS_STORE_COMMIT, |req| {
        Ok(json!({ "json": req["candidateJson"] }))
    });
    backend.on(names::PHOTO_WATERMARK_PRESET_CACHE_PLAN, |req| {
        let mut saved = req["draft"].clone();
        saved["id"] = json!("preset-1");
        saved["name"] = req["name"].clone();
        Ok(json!({
            "saved": saved,
            "landscapePath": "",
            "portraitPath": ""
        }))
    });
    backend.on(names::PHOTO_WATERMARK_PRESET_REMOVE_CACHE, |_| {
        Ok(json!({}))
    });
    let out_for_plan = out.clone();
    backend.on(names::PHOTO_WATERMARK_OUTPUT_EXPORT_PLAN, move |req| {
        let items = req["items"].as_array().cloned().unwrap_or_default();
        let mut pending = Vec::new();
        let mut request = Vec::new();
        for (idx, item) in items.iter().enumerate() {
            let source = item["sourcePath"].as_str().unwrap_or_default().to_string();
            let target = format!("{out_for_plan}\\out-{idx}.jpg");
            pending.push(json!({
                "itemIndex": idx,
                "sourcePath": source,
                "temporary": format!("{out_for_plan}\\tmp-{idx}.jpg"),
                "target": target,
                "extension": ".jpg"
            }));
            request.push(json!({
                "index": idx,
                "sourcePath": source,
                "watermarkPath": "",
                "outputPath": format!("{out_for_plan}\\tmp-{idx}.jpg"),
                "extension": ".jpg",
                "quality": 95,
                "keepMetadata": true,
                "opacity": 1.0,
                "x": 0,
                "y": 0,
                "width": 100,
                "height": 100
            }));
        }
        Ok(json!({
            "pending": pending,
            "request": request,
            "stagingDirectories": [],
            "parallelism": 1
        }))
    });
    backend.on(names::WATERMARK_RENDER_BATCH, |req| {
        let items = req["items"].as_array().cloned().unwrap_or_default();
        let rendered: Vec<serde_json::Value> = items
            .iter()
            .enumerate()
            .map(|(i, _)| {
                json!({
                    "index": i,
                    "ok": true,
                    "cancelled": false,
                    "data": { "index": i, "width": 200, "height": 100, "bytes": 1024 }
                })
            })
            .collect();
        Ok(json!({ "workerThreads": 1, "items": rendered }))
    });
    backend.on(names::PHOTO_WATERMARK_OUTPUT_PUBLISH_PLANNED, move |req| {
        let pending = req["pending"].as_array().cloned().unwrap_or_default();
        let indices: Vec<usize> = req["successfulIndices"]
            .as_array()
            .map(|a| {
                a.iter()
                    .filter_map(|v| v.as_u64().map(|n| n as usize))
                    .collect()
            })
            .unwrap_or_default();
        let outputs: Vec<serde_json::Value> = indices
            .iter()
            .filter_map(|i| pending.get(*i))
            .map(|p| {
                json!({
                    "sourcePath": p["sourcePath"],
                    "path": p["target"]
                })
            })
            .collect();
        Ok(json!({ "outputs": outputs, "failures": [] }))
    });
    backend.on(names::PHOTO_WATERMARK_OUTPUT_CLEANUP, |_| Ok(json!({})));
}

fn all_labels(window: &gpui_kit::Window) -> Vec<String> {
    window
        .elements()
        .into_iter()
        .filter_map(|el| el.label().map(|s| s.to_string()))
        .collect()
}

#[gpui_kit::test]
async fn watermark_empty_state_and_preset_panel_render_without_text_or_tiled_controls(
    cx: &mut TestAppContext,
) {
    let root = fresh_dir("empty");
    let backend = Arc::new(FakeBackend::new());
    backend.on(names::SETTINGS_STORE_COMMIT, |req| {
        Ok(json!({ "json": req["candidateJson"] }))
    });
    cx.update(|cx| init_app_with(backend.clone(), root.clone(), cx));
    let (handle, page) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(1240.0), px(1100.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| WatermarkPage::new(window, cx)),
            )
        })
        .await
        .unwrap();
    cx.run_until_parked();

    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        // 空状态与预设面板的基础控件存在
        assert!(window.try_find("WatermarkPage").is_some());
        assert!(window.try_find("WatermarkPresetSelect").is_some());
        assert!(window.try_find("WatermarkModeSegmented").is_some());
        assert!(window.try_find("WatermarkExportButton").is_some());
        assert!(window.try_find("WatermarkAddFilesButton").is_some());
        assert!(window.try_find("WatermarkClearButton").is_some());

        let labels = all_labels(window);
        let joined = labels.join("|");
        assert!(
            joined.contains("默认水印"),
            "预设名称应显示在面板中：{joined}"
        );
        // 硬性领域红线：绝不出现文字水印或平铺水印控件
        for forbidden in [
            "文字水印",
            "平铺水印",
            "文字",
            "平铺",
            "Tiled",
            "TextWatermark",
            "TiledWatermark",
        ] {
            assert!(
                !joined.contains(forbidden),
                "不应渲染红线功能 `{forbidden}`：{joined}"
            );
        }
        // 初始为全画幅模式：不显示局部九宫格锚点
        assert!(window.try_find("WatermarkAnchor0").is_none());
        assert!(page.read(cx).queue.is_empty());
        assert_eq!(page.read(cx).stats_counts(), (0, 0, 0));
    })
    .unwrap();
    let _ = std::fs::remove_dir_all(&root);
}

#[gpui_kit::test]
async fn watermark_mode_anchor_slider_and_preset_persistence(cx: &mut TestAppContext) {
    let root = fresh_dir("preset");
    let backend = Arc::new(FakeBackend::new());
    install_export_stubs(&backend, &root);
    let land_png = root.join("land.png");
    let port_png = root.join("port.png");
    write_png(&land_png, 120, 40, [255, 255, 255, 180]);
    write_png(&port_png, 40, 120, [255, 255, 255, 180]);

    cx.update(|cx| init_app_with(backend.clone(), root.clone(), cx));
    let (handle, page) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(1240.0), px(1100.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| WatermarkPage::new(window, cx)),
            )
        })
        .await
        .unwrap();
    cx.run_until_parked();

    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        // 切换到局部模式
        window.click("WatermarkModeSegmented-1", cx);
        window.render_frame(cx);
        assert_eq!(page.read(cx).active_preset().unwrap().overlay_mode, 1);
        assert!(window.try_find("WatermarkAnchor0").is_some());

        // 点击九宫格锚点，选中左上且偏移清零
        page.update(cx, |p, cx| p.set_offset_percent(true, 12.0, cx));
        window.render_frame(cx);
        window.click("WatermarkAnchor0", cx);
        assert_eq!(page.read(cx).active_placement(false).anchor, 0);
        assert_eq!(page.read(cx).active_placement(false).offset_x_percent, 0.0);

        // 滑杆数值变化（由 Slider 回调调用页面方法）
        page.update(cx, |p, cx| {
            p.set_opacity_percent(72.0, cx);
            p.set_scale_percent(33.0, cx);
            p.set_margin_percent(8.0, cx);
            p.set_offset_percent(false, 5.0, cx);
        });
        window.render_frame(cx);
        let preset = page.read(cx).active_preset().unwrap().clone();
        assert!((preset.opacity - 0.72).abs() < 1e-6);
        let placement = page.read(cx).active_placement(false);
        assert_eq!(placement.scale_percent, 33.0);
        assert_eq!(placement.margin_percent, 8.0);
        assert_eq!(placement.offset_y_percent, 5.0);

        // 全画幅适配切换
        page.update(cx, |p, cx| p.set_overlay_mode(0, window, cx));
        window.render_frame(cx);
        window.click("WatermarkFitSegmented-1", cx);
        assert_eq!(page.read(cx).active_preset().unwrap().full_frame_fit, 1);

        // 选择横竖版透明 PNG
        page.update(cx, |p, cx| {
            p.select_slot_png(&land_png.to_string_lossy(), false, window, cx);
            p.select_slot_png(&port_png.to_string_lossy(), true, window, cx);
        });
        window.render_frame(cx);
        let preset = page.read(cx).active_preset().unwrap().clone();
        assert!(page.read(cx).slot_ready(&preset, false));
        assert!(page.read(cx).slot_ready(&preset, true));

        // 新建预设并命名后保存：写回 settings.json 的 PascalCase Watermark 节点
        page.update(cx, |p, cx| p.open_new_preset_modal(window, cx));
        assert!(matches!(
            page.read(cx).modal,
            WatermarkModal::PresetName {
                mode: NameModalMode::New,
                ..
            }
        ));
        page.update(cx, |p, cx| {
            p.name_input.update(cx, |input, cx| {
                input.set_value("品牌水印", window, cx);
            });
            p.confirm_name_modal(window, cx);
        });
        page.update(cx, |p, cx| {
            // 新预设需要重新选择横竖版 PNG 后才能保存
            p.select_slot_png(&land_png.to_string_lossy(), false, window, cx);
            p.select_slot_png(&port_png.to_string_lossy(), true, window, cx);
            p.save_active_preset(window, cx);
        });

        let doc = cx.global::<AppState>().settings.snapshot();
        let watermark = doc.raw().get("Watermark").cloned().unwrap_or_default();
        assert_eq!(watermark["ActivePresetId"], json!("preset-1"));
        let names: Vec<String> = watermark["Presets"]
            .as_array()
            .unwrap()
            .iter()
            .filter_map(|p| p["Name"].as_str().map(|s| s.to_string()))
            .collect();
        assert!(
            names.contains(&"品牌水印".to_string()),
            "预设应持久化：{names:?}"
        );
        assert_eq!(page.read(cx).active_preset().unwrap().name, "品牌水印");
        assert!(
            backend
                .calls()
                .iter()
                .any(|(op, _)| op == names::PHOTO_WATERMARK_PRESET_CACHE_PLAN)
        );

        // 删除预设走确认弹窗并调用 remove_preset_cache
        page.update(cx, |p, cx| p.open_delete_preset_modal(cx));
        assert_eq!(page.read(cx).modal, WatermarkModal::DeletePreset);
        page.update(cx, |p, cx| p.confirm_delete_preset(window, cx));
        assert!(
            backend
                .calls()
                .iter()
                .any(|(op, _)| op == names::PHOTO_WATERMARK_PRESET_REMOVE_CACHE)
        );
    })
    .unwrap();

    let _ = std::fs::remove_dir_all(&root);
}

#[gpui_kit::test]
async fn watermark_import_override_and_batch_export_flow(cx: &mut TestAppContext) {
    let root = fresh_dir("export");
    let src = root.join("source");
    let out = root.join("out");
    std::fs::create_dir_all(&src).unwrap();
    std::fs::create_dir_all(&out).unwrap();
    let land_photo = src.join("wide.png");
    let port_photo = src.join("tall.png");
    write_png(&land_photo, 200, 100, [40, 80, 160, 255]);
    write_png(&port_photo, 100, 200, [160, 80, 40, 255]);
    let land_wm = root.join("wm-land.png");
    let port_wm = root.join("wm-port.png");
    write_png(&land_wm, 80, 30, [255, 255, 255, 200]);
    write_png(&port_wm, 30, 80, [255, 255, 255, 200]);

    let backend = Arc::new(FakeBackend::new());
    install_export_stubs(&backend, &out);
    cx.update(|cx| init_app_with(backend.clone(), root.clone(), cx));
    let (handle, page) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(1240.0), px(1000.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| WatermarkPage::new(window, cx)),
            )
        })
        .await
        .unwrap();
    cx.run_until_parked();

    // 通过外部路径导航参数导入（模拟 System Events 拖入）
    cx.update_window(handle, |_, window, cx| {
        // 使用页面公开方法等价于 on_enter(NavParam::Paths)
        page.update(cx, |p, cx| {
            p.enqueue_paths(vec![land_photo.clone(), port_photo.clone()], window, cx);
        });
    })
    .unwrap();
    cx.run_until_parked();

    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        let p = page.read(cx);
        assert_eq!(p.queue.len(), 2, "两张图片应入队");
        assert_eq!(p.queue[0].display_width, 200);
        assert_eq!(p.queue[0].display_height, 100);
        assert_eq!(p.queue[1].display_width, 100);
        assert_eq!(p.queue[1].display_height, 200);
        assert_eq!(p.stats_counts(), (1, 1, 2));
        assert!(p.selected_index.is_some());
    })
    .unwrap();
    cx.run_until_parked();

    // 覆盖模式切换：第二张设为跳过（3）
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        window.click("WatermarkOverride-1-3", cx);
        assert_eq!(page.read(cx).queue[1].override_mode, 3);
        // 第一张设为跳过后再改回自动
        window.click("WatermarkOverride-0-3", cx);
        assert_eq!(page.read(cx).queue[0].override_mode, 3);
        window.click("WatermarkOverride-0-0", cx);
        assert_eq!(page.read(cx).queue[0].override_mode, 0);
    })
    .unwrap();

    // 选择横竖版水印并保存预设；随后执行导出
    cx.update_window(handle, |_, window, cx| {
        page.update(cx, |p, cx| {
            p.select_slot_png(&land_wm.to_string_lossy(), false, window, cx);
            p.select_slot_png(&port_wm.to_string_lossy(), true, window, cx);
            p.save_active_preset(window, cx);
        });
    })
    .unwrap();
    cx.run_until_parked();

    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        let p = page.read(cx);
        let preset = p.active_preset().unwrap();
        assert!(p.slot_ready(preset, false));
        assert!(p.slot_ready(preset, true));
        assert_eq!(p.row_status(&p.queue[0], Some(preset)), "待处理");
        assert_eq!(p.row_status(&p.queue[1], Some(preset)), "跳过");
    })
    .unwrap();

    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        window.click("WatermarkExportButton", cx);
    })
    .unwrap();
    cx.run_until_parked();

    cx.update_window(handle, |_, window, cx| {
        let p = page.read(cx);
        assert!(!p.is_exporting, "导出应已完成");
        assert_eq!(p.queue[0].status, "已完成");
        assert_eq!(p.queue[1].status, "跳过");
        assert!(p.feedback.contains("已导出 1 张"), "反馈：{}", p.feedback);
        assert!(
            backend
                .calls()
                .iter()
                .any(|(op, _)| op == names::WATERMARK_RENDER_BATCH)
        );
        assert!(
            backend
                .calls()
                .iter()
                .any(|(op, _)| op == names::PHOTO_WATERMARK_OUTPUT_PUBLISH_PLANNED)
        );
        let _ = window;
    })
    .unwrap();
    cx.run_until_parked();

    let _ = std::fs::remove_dir_all(&root);
}
