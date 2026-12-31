#![allow(clippy::unwrap_used)]

use gpui_kit::test::{TestEventExt, TestWindowExt};
use gpui_kit::{
    App, AppContext as _, Bounds, Focusable as _, TestAppContext, VisualTestContext, WindowBounds,
    WindowOptions, px, size,
};
use mt_app::app_state::AppState;
use mt_app::pages::format_convert::{FormatConvertPage, FormatFilter, FormatItemStatus};
use mt_app::pages::photo_layout::PhotoLayoutPage;
use mt_app::pages::settings::{SettingsPage, SettingsSection};
use mt_app::pages::{NavParam, PageId, PageSlot, StudioPage};
use mt_app::shell::AppShell;
use mt_app::shell::shortcuts::bind_shell_keys;
use mt_backend::{BackendError, FakeBackend};
use mt_contract::Operation as _;
use mt_contract::format::FormatPathOutputDir;
use mt_contract::ops::names;
use mt_contract::photo_layout::{LayoutMode, PhotoLayoutPrepareExport};
use mt_contract::settings::{SettingsBackupCanRollback, SortStateTryNormalizeFolderName};
use mt_platform::PlatformBundle;
use mt_ui::{ACCENT_PRESETS, ActiveTokens as _, Scheme};
use serde_json::json;
use std::path::PathBuf;
use std::sync::Arc;
use std::sync::atomic::{AtomicUsize, Ordering};

fn init_app_with(backend: Arc<FakeBackend>, root: PathBuf, cx: &mut App) {
    mt_ui::init(cx);
    bind_shell_keys(cx);
    let platform = PlatformBundle::fake(root);
    cx.set_global(AppState::new_with_parts(backend, platform, None));
    AppState::apply_appearance(cx);
}

fn fresh_dir(tag: &str) -> PathBuf {
    let d = std::env::temp_dir().join(format!("mt-tpl-{tag}-{}", uuid::Uuid::new_v4().simple()));
    let _ = std::fs::create_dir_all(&d);
    d
}

fn write_tiny_png(path: &std::path::Path, w: u32, h: u32) {
    let img = image::RgbaImage::from_pixel(w, h, image::Rgba([64, 128, 220, 255]));
    img.save(path).expect("save tiny png");
}

#[gpui_kit::test]
async fn format_convert_covers_empty_partial_failure_cancel_and_backend_error(
    cx: &mut TestAppContext,
) {
    let root = fresh_dir("fmt");
    let fake_ffmpeg = root.join("ffmpeg.exe");
    let fake_ffprobe = root.join("ffprobe.exe");
    std::fs::write(&fake_ffmpeg, b"stub").unwrap();
    std::fs::write(&fake_ffprobe, b"stub").unwrap();
    let wav1 = root.join("a.wav");
    let wav2 = root.join("b.wav");
    let ncm1 = root.join("c.ncm");
    std::fs::write(&wav1, b"RIFF").unwrap();
    std::fs::write(&wav2, b"RIFF").unwrap();
    std::fs::write(&ncm1, b"CTENFDAM").unwrap();

    let backend = Arc::new(FakeBackend::new());
    backend.on(names::FORMAT_CATALOG_EXPAND, |req| {
        Ok(json!({ "files": req["paths"] }))
    });
    backend.on(names::FORMAT_CATALOG_CLASSIFY, |req| {
        let p = req["path"]
            .as_str()
            .unwrap_or_default()
            .to_ascii_lowercase();
        if p.ends_with(".wav") {
            Ok(json!({ "category": "audio", "badge": "WAV" }))
        } else {
            Ok(json!({ "category": null, "badge": "" }))
        }
    });
    backend.on(names::FORMAT_CATALOG_TARGETS, |_| {
        Ok(json!({
            "targets": [
                {
                    "id": "flac",
                    "displayLabel": "FLAC · 无损",
                    "shortName": "FLAC",
                    "extension": ".flac",
                    "isLossless": true,
                    "isOriginalRestore": false
                },
                {
                    "id": "mp3",
                    "displayLabel": "MP3 · 320k",
                    "shortName": "MP3",
                    "extension": ".mp3",
                    "isLossless": false,
                    "isOriginalRestore": false
                }
            ]
        }))
    });
    backend.on(names::FORMAT_CATALOG_DEFAULT, |_| {
        Ok(json!({ "targetId": "flac" }))
    });
    backend.on(names::FORMAT_PROBE, |_| {
        Ok(json!({
            "probed": true,
            "durationSeconds": 12.4,
            "videoCodec": "",
            "audioCodec": "pcm_s16le",
            "hasVideo": false,
            "hasAudio": true,
            "audioBitsPerSample": 16,
            "width": 0,
            "height": 0
        }))
    });
    backend.on(FormatPathOutputDir::NAME, {
        let r = root.clone();
        move |_| Ok(json!({ "directory": r.to_string_lossy() }))
    });
    backend.on(names::FORMAT_PATH_RESOLVE, {
        let r = root.clone();
        move |req| {
            let ext = req["extension"].as_str().unwrap_or(".flac");
            let idx = req["reservedPaths"]
                .as_array()
                .map(|a| a.len())
                .unwrap_or(0);
            Ok(json!({ "path": r.join(format!("out-{idx}{ext}")).to_string_lossy() }))
        }
    });
    backend.on(names::FORMAT_HISTORY_LOAD, |_| Ok(json!({ "entries": [] })));
    backend.on(names::FORMAT_HISTORY_SAVE, |req| {
        let first = req["paths"]
            .as_array()
            .and_then(|a| a.first())
            .and_then(|v| v.as_str());
        Ok(json!({ "succeededPath": first }))
    });

    // 控制模式：0=部分失败（第一成功、第二失败），1=取消，2=后端硬报错
    let mode = Arc::new(AtomicUsize::new(0));
    let call_counter = Arc::new(AtomicUsize::new(0));
    {
        let mode_c = mode.clone();
        let cnt_c = call_counter.clone();
        let r = root.clone();
        backend.on(names::FORMAT_CONVERT, move |req| {
            let m = mode_c.load(Ordering::SeqCst);
            let n = cnt_c.fetch_add(1, Ordering::SeqCst);
            if m == 1 {
                return Err(BackendError::Cancelled { partial: None });
            }
            if m == 2 {
                return Err(BackendError::Failed {
                    message: "编码器初始化失败".into(),
                    partial: None,
                });
            }
            let out_path = req["finalPath"].as_str().unwrap_or_default().to_string();
            if n == 0 {
                let _ = std::fs::write(&out_path, b"fLaC");
                Ok(json!({
                    "result": {
                        "success": true,
                        "cancelled": false,
                        "outputPath": out_path,
                        "outputExtension": ".flac",
                        "usedTranscode": false,
                        "summaryText": "无损转封装完成",
                        "errorMessage": "",
                        "published": true
                    }
                }))
            } else {
                let _ = r;
                Ok(json!({
                    "result": {
                        "success": false,
                        "cancelled": false,
                        "outputPath": "",
                        "outputExtension": ".flac",
                        "usedTranscode": false,
                        "summaryText": "",
                        "errorMessage": "源文件已损坏",
                        "published": false
                    }
                }))
            }
        });
    }

    cx.update(|cx| init_app_with(backend.clone(), root.clone(), cx));
    let (handle, page) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(1200.0), px(860.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| FormatConvertPage::new(window, cx)),
            )
        })
        .await
        .unwrap();

    // 等初始工具探测完成
    cx.run_until_parked();

    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        // 1. 空队列 + FFmpeg 缺失提示 -> 点「前往设置下载」发出跳转请求
        assert!(page.read(cx).ffmpeg_missing);
        window.click("FormatConvertGoTools", cx);
        let nav = cx
            .global::<AppState>()
            .last_nav_request
            .lock()
            .unwrap()
            .clone();
        assert_eq!(
            nav,
            Some((PageId::Settings, Some(NavParam::Section("tools".into()))))
        );

        // 注入可用 ffmpeg/ffprobe 并导入 2 个 WAV + 1 个 NCM 加密音乐
        page.update(cx, |p, cx| {
            p.ffmpeg_path = fake_ffmpeg.to_string_lossy().into_owned();
            p.ffprobe_path = fake_ffprobe.to_string_lossy().into_owned();
            p.ffmpeg_missing = false;
            p.enqueue_paths(vec![wav1.clone(), wav2.clone(), ncm1.clone()], window, cx);
        });
    })
    .unwrap();
    cx.run_until_parked();

    // 2. 验证分类筛选计数、逐项流信息探测（FORMAT_PROBE）与过滤
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        assert_eq!(page.read(cx).category_counts(), (3, 2, 0, 0, 1));
        let first_stream = page.read(cx).items[0]
            .stream_info
            .clone()
            .expect("音频入队后应后台调用 probe_stream 填充 stream_info");
        assert!(first_stream.probed);
        assert_eq!(first_stream.audio_codec, "pcm_s16le");
        assert_eq!(first_stream.audio_bits_per_sample, 16);
        assert!(
            page.read(cx).items[2].stream_info.is_none(),
            "加密音乐项不调用 ffprobe"
        );
        window.click("FormatFilterEncrypted", cx);
        assert_eq!(page.read(cx).filter, FormatFilter::Encrypted);
        assert_eq!(page.read(cx).filtered_indices().len(), 1);
        window.click("FormatFilterAll", cx);
        // 移出 ncm 项，专注测 2 个 WAV 的部分失败场景
        let ncm_id = page.read(cx).items[2].id.clone();
        page.update(cx, |p, cx| p.remove_item(&ncm_id, cx));
        window.render_frame(cx);
        window.click("FormatConvertStart", cx);
    })
    .unwrap();
    cx.run_until_parked();

    // 3. 断言部分失败：1 成功 + 1 失败，历史写入 2 条，失败数 = 1
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        let p = page.read(cx);
        assert!(!p.is_converting);
        assert_eq!(p.items[0].status, FormatItemStatus::Done);
        assert_eq!(p.items[1].status, FormatItemStatus::Failed);
        assert_eq!(p.failed_count(), 1);
        assert_eq!(p.history.len(), 2);

        // 4. 取消场景：重跑失败项并让后端返回 Cancelled -> 不新增历史记录
        mode.store(1, Ordering::SeqCst);
        window.click("FormatConvertStart", cx);
    })
    .unwrap();
    cx.run_until_parked();

    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        let p = page.read(cx);
        assert_eq!(p.items[1].status, FormatItemStatus::Cancelled);
        assert_eq!(p.history.len(), 2, "取消项不得写入历史记录");

        // 5. 后端报错场景：返回 BackendError::Failed -> 标记失败并新增失败历史
        mode.store(2, Ordering::SeqCst);
        window.click("FormatConvertStart", cx);
    })
    .unwrap();
    cx.run_until_parked();

    cx.update_window(handle, |_, _, cx| {
        let p = page.read(cx);
        assert_eq!(p.items[1].status, FormatItemStatus::Failed);
        assert!(p.items[1].error_message.contains("编码器初始化失败"));
        assert_eq!(p.history.len(), 3);
    })
    .unwrap();

    let _ = std::fs::remove_dir_all(&root);
}

#[gpui_kit::test]
async fn settings_covers_theme_accent_jump_rail_mcp_and_readonly_guard(cx: &mut TestAppContext) {
    let root = fresh_dir("settings");
    let backend = Arc::new(FakeBackend::new());
    backend.on(names::SETTINGS_STORE_COMMIT, |req| {
        Ok(json!({ "json": req["candidateJson"] }))
    });
    backend.on(SettingsBackupCanRollback::NAME, |_| {
        Ok(json!({ "canRollback": false }))
    });
    backend.on(names::INGEST_TEMPLATE_RESOLVE, |req| {
        Ok(json!({ "path": format!("D:\\MediaIngest\\{}", req["template"].as_str().unwrap_or("")) }))
    });
    backend.on(SortStateTryNormalizeFolderName::NAME, |req| {
        let s = req["batchNameOrPath"].as_str().unwrap_or_default().trim();
        if s.contains('/') {
            Ok(json!({ "ok": false, "normalized": "", "error": "目录名不能包含斜杠" }))
        } else {
            Ok(json!({ "ok": true, "normalized": s, "error": "" }))
        }
    });

    cx.update(|cx| init_app_with(backend.clone(), root.clone(), cx));
    let (handle, page) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(1160.0), px(860.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| SettingsPage::new(window, cx)),
            )
        })
        .await
        .unwrap();
    cx.run_until_parked();

    // 在设置页打开账号弹窗，弹窗关闭后外壳快捷键应恢复。
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        window.click("ParserAccountManage", cx);
        window.render_frame(cx);
        assert!(window.try_find("ParserAccountDialog").is_some());
        assert!(page.read(cx).blocks_shell_shortcuts(cx));
        window.click("ParserAccountCancel", cx);
        window.render_frame(cx);
        assert!(window.try_find("ParserAccountDialog").is_none());
        assert!(!page.read(cx).blocks_shell_shortcuts(cx));
    })
    .unwrap();

    // 1. 左侧 7 分区跳栏（自动滚动定位）+ 切换深色主题 + 自定义强调色预设 + MCP 复制
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        for sec in SettingsSection::ALL {
            window.click(sec.jump_id(), cx);
            assert_eq!(page.read(cx).active_section, sec);
        }

        // 跳转到外观分区，使主题与强调色色块进入可视区域
        window.click(SettingsSection::Appearance.jump_id(), cx);
        window.render_frame(cx);

        window.click("SettingsThemeDark", cx);
        assert_eq!(page.read(cx).doc.theme_mode(), "Dark");
        assert_eq!(cx.tokens().scheme, Scheme::Dark);

        window.click("SettingsFollowAccent", cx);
        assert!(!page.read(cx).doc.follow_accent_color());
        window.render_frame(cx);

        window.click("SettingsCustomAccent-swatch-2", cx);
        assert_eq!(
            page.read(cx).doc.custom_accent_color(),
            ACCENT_PRESETS[2].hex
        );

        // 跳转到 AI 接入分区，使 MCP 开关与复制按钮进入可视区域
        window.click(SettingsSection::AiAccess.jump_id(), cx);
        window.render_frame(cx);

        window.click("SettingsAiAccessEnabled", cx);
        assert!(page.read(cx).doc.ai_access_enabled());
        window.click("SettingsCopyMcpJson", cx);
    })
    .unwrap();
    cx.run_until_parked();

    // 校验剪贴板确实写入含 `--mcp` 的配置，且 `settings.store.commit` 没有陷入回填循环
    cx.update(|cx| {
        let clip = cx.read_from_clipboard().and_then(|c| c.text());
        assert!(
            clip.as_deref().is_some_and(|s| s.contains("--mcp")),
            "复制 MCP JSON 应写入剪贴板"
        );
        let commits = backend
            .calls()
            .into_iter()
            .filter(|(op, _)| op == names::SETTINGS_STORE_COMMIT)
            .count();
        assert!(
            commits <= 6,
            "回填不应触发保存回路，实际 commit 次数：{commits}"
        );
    });

    // 2. 只读保护：损坏 settings.json 时拒绝写入覆盖
    cx.update_window(handle, |_, window, cx| {
        let before_commits = backend
            .calls()
            .into_iter()
            .filter(|(op, _)| op == names::SETTINGS_STORE_COMMIT)
            .count();
        page.update(cx, |p, cx| {
            p.read_only_error = Some("JSON 语法损坏".into());
            p.set_theme_mode("Light", cx);
        });
        window.render_frame(cx);
        assert_eq!(page.read(cx).doc.theme_mode(), "Dark");
        let after_commits = backend
            .calls()
            .into_iter()
            .filter(|(op, _)| op == names::SETTINGS_STORE_COMMIT)
            .count();
        assert_eq!(before_commits, after_commits, "只读模式下禁止调用 commit");
    })
    .unwrap();

    let _ = std::fs::remove_dir_all(&root);
}

#[gpui_kit::test]
async fn photo_layout_covers_mixed_import_modes_reorder_undo_and_export_outcomes(
    cx: &mut TestAppContext,
) {
    let root = fresh_dir("layout");
    let land_path = root.join("land.png");
    let square_path = root.join("square.png");
    let port_path = root.join("port.png");
    write_tiny_png(&land_path, 320, 200);
    write_tiny_png(&square_path, 240, 240);
    write_tiny_png(&port_path, 200, 320);

    let backend = Arc::new(FakeBackend::new());
    let export_mode = Arc::new(AtomicUsize::new(0)); // 0=成功, 1=PNG超限, 2=取消, 3=报错

    backend.on(names::PHOTO_LAYOUT_SETTINGS_NORMALIZE, |req| {
        let mb = req["maximumFileSizeMegabytes"].as_f64().unwrap_or(3.0);
        Ok(json!({
            "settings": req,
            "maxBytes": (mb * 1024.0 * 1024.0) as i64,
            "backgroundR": 255,
            "backgroundG": 255,
            "backgroundB": 255
        }))
    });
    backend.on(PhotoLayoutPrepareExport::NAME, |req| {
        Ok(json!({
            "jobs": [{
                "key": "landscape",
                "bounds": { "left": 0.0, "top": 0.0, "width": 1200.0, "height": 600.0 },
                "pixelsPerUnit": 1.0,
                "photos": req["landscape"]
            }],
            "watermark": null
        }))
    });
    let staging = root.join("staging");
    let out_dir = root.join("out");
    std::fs::create_dir_all(&staging).unwrap();
    std::fs::create_dir_all(&out_dir).unwrap();
    {
        let st = staging.clone();
        backend.on(names::PHOTO_LAYOUT_WORKFLOW_BEGIN, move |_| {
            Ok(json!({ "stagingDirectory": st.to_string_lossy() }))
        });
    }
    {
        let od = out_dir.clone();
        backend.on(names::PHOTO_LAYOUT_WORKFLOW_PLAN_PATHS, move |req| {
            let ext = req["extension"].as_str().unwrap_or(".jpg");
            Ok(json!({ "paths": [od.join(format!("collage{ext}")).to_string_lossy()] }))
        });
    }
    {
        let em = export_mode.clone();
        backend.on(names::LAYOUT_EXPORT_BATCH, move |_| {
            match em.load(Ordering::SeqCst) {
                0 => Ok(json!({
                    "items": [{
                        "index": 0,
                        "ok": true,
                        "cancelled": false,
                        "data": { "index": 0, "width": 1200, "height": 600, "bytes": 512000, "quality": 92 }
                    }]
                })),
                1 => Ok(json!({
                    "items": [{
                        "index": 0,
                        "ok": true,
                        "cancelled": false,
                        "data": { "index": 0, "width": 1200, "height": 600, "bytes": 9000000, "quality": 100 }
                    }]
                })),
                2 => Err(BackendError::Cancelled { partial: None }),
                _ => Err(BackendError::Failed {
                    message: "磁盘空间不足".into(),
                    partial: None,
                }),
            }
        });
    }
    {
        let od = out_dir.clone();
        backend.on(names::PHOTO_LAYOUT_WORKFLOW_PUBLISH, move |_| {
            let f = od.join("collage.jpg");
            let _ = std::fs::write(&f, b"JPEG");
            Ok(json!({ "generated": [f.to_string_lossy()] }))
        });
    }
    backend.on(names::PHOTO_LAYOUT_WORKFLOW_CLEANUP, |_| Ok(json!({})));

    cx.update(|cx| init_app_with(backend.clone(), root.clone(), cx));
    let (handle, page) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(1240.0), px(860.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| PhotoLayoutPage::new(window, cx)),
            )
        })
        .await
        .unwrap();
    cx.run_until_parked();

    // 1. 混合导入触发选择弹窗 -> 点「分组全部导入」，方图归入横图组（2 横 + 1 竖）
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        page.update(cx, |p, cx| {
            p.import_paths(
                vec![land_path.clone(), square_path.clone(), port_path.clone()],
                window,
                cx,
            );
        });
    })
    .unwrap();
    cx.run_until_parked();

    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        assert!(page.read(cx).pending_mixed_import.is_some());
        window.click("PhotoLayoutMixedBoth", cx);
        let p = page.read(cx);
        assert_eq!(p.landscape.len(), 2, "横图与方图应归入横图组");
        assert_eq!(p.portrait.len(), 1);
    })
    .unwrap();
    cx.run_until_parked();

    // 2. 四模式切换 + 重排 + 撤销/重做（校验首次适应缩放与预览解码到位）
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        window.click("PhotoLayoutModeGrid", cx);
        window.render_frame(cx);
        let p = page.read(cx);
        assert_eq!(p.active_mode(), LayoutMode::Grid);
        assert!(
            !p.previews.is_empty(),
            "导入照片后应解码出预览位图（RenderImage）"
        );
        assert!(
            p.viewport.zoom < 1.0,
            "大画布首次排版后应自动适应视口，实际 zoom={}",
            p.viewport.zoom
        );

        let first_before = page.read(cx).landscape[0].source_path.clone();
        page.update(cx, |p, cx| p.reorder_photo(0, 2, window, cx));
        assert_ne!(page.read(cx).landscape[0].source_path, first_before);

        window.click("PhotoLayoutUndo", cx);
        assert_eq!(page.read(cx).landscape[0].source_path, first_before);

        window.click("PhotoLayoutRedo", cx);
        assert_ne!(page.read(cx).landscape[0].source_path, first_before);

        // 3. 导出成功
        window.click("PhotoLayoutExport", cx);
    })
    .unwrap();
    cx.run_until_parked();

    cx.update_window(handle, |_, window, cx| {
        let banner = page.read(cx).status_banner.clone();
        assert_eq!(
            banner.as_ref().map(|b| b.1.as_str()),
            Some("导出完成"),
            "导出结果异常：{banner:?}"
        );

        // 4. 取消导出
        export_mode.store(2, Ordering::SeqCst);
        window.click("PhotoLayoutExport", cx);
    })
    .unwrap();
    cx.run_until_parked();

    cx.update_window(handle, |_, window, cx| {
        let banner = page.read(cx).status_banner.clone();
        assert_eq!(banner.as_ref().map(|b| b.1.as_str()), Some("已取消导出"));

        // 5. 后端报错
        export_mode.store(3, Ordering::SeqCst);
        window.click("PhotoLayoutExport", cx);
    })
    .unwrap();
    cx.run_until_parked();

    cx.update_window(handle, |_, window, cx| {
        let banner = page.read(cx).status_banner.clone();
        assert_eq!(banner.as_ref().map(|b| b.1.as_str()), Some("导出失败"));
        assert!(banner.unwrap().2.contains("磁盘空间不足"));

        // 6. 释放预览显存缓存不报错
        page.update(cx, |p, _| p.drop_all_preview_images(window));
        assert!(page.read(cx).previews.is_empty());
    })
    .unwrap();

    let _ = std::fs::remove_dir_all(&root);
}

#[gpui_kit::test]
async fn template_pages_survive_100_150_200_dpi_scales_and_narrow_wide_resizes(
    cx: &mut TestAppContext,
) {
    let root = fresh_dir("dpi");
    let backend = Arc::new(FakeBackend::new());
    cx.update(|cx| init_app_with(backend, root.clone(), cx));

    let (handle, shell) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(1280.0), px(860.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| AppShell::new(PageId::FormatConvert, window, cx)),
            )
        })
        .await
        .unwrap();

    let mut vcx = VisualTestContext::from_window(handle, cx);
    for page in [PageId::FormatConvert, PageId::Settings, PageId::PhotoLayout] {
        vcx.update(|window, cx| {
            shell.update(cx, |s, cx| s.navigate(page, None, window, cx));
        });
        vcx.run_until_parked();

        for &scale in &[1.0_f32, 1.5_f32, 2.0_f32] {
            vcx.simulate_scale_factor_change(scale);
            for &(w, h) in &[(580.0_f32, 760.0_f32), (1280.0_f32, 860.0_f32)] {
                vcx.simulate_resize(size(px(w), px(h)));
                vcx.update(|window, cx| {
                    assert!(
                        (window.scale_factor() - scale).abs() < 1e-3,
                        "缩放因子应切换到 {scale}，实际 {}",
                        window.scale_factor()
                    );
                    window.render_frame(cx);
                    let vp = window.viewport_size();
                    assert!(f32::from(vp.width) > 0.0 && f32::from(vp.height) > 0.0);
                });
            }
        }
    }

    let _ = std::fs::remove_dir_all(&root);
}

#[gpui_kit::test]
async fn photo_layout_keyboard_focus_receives_space_and_undo_redo_via_shell(
    cx: &mut TestAppContext,
) {
    let root = fresh_dir("pl-keys");
    let img_a = root.join("a.png");
    let img_b = root.join("b.png");
    write_tiny_png(&img_a, 80, 50);
    write_tiny_png(&img_b, 80, 50);

    let backend = Arc::new(FakeBackend::new());
    cx.update(|cx| init_app_with(backend, root.clone(), cx));

    let (handle, shell) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(1240.0), px(860.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| AppShell::new(PageId::Home, window, cx)),
            )
        })
        .await
        .unwrap();

    // 焦点先落在外壳上，再切到照片拼版页（验证焦点自动转交到 PhotoLayoutPage）
    let pl_entity = cx
        .update_window(handle, |_, window, cx| {
            let shell_fh = shell.read(cx).focus_handle(cx);
            window.focus(&shell_fh, cx);
            window.render_frame(cx);

            shell.update(cx, |s, cx| {
                s.navigate(PageId::PhotoLayout, None, window, cx);
            });
            window.render_frame(cx);

            match shell.read(cx).page_slot(PageId::PhotoLayout) {
                Some(PageSlot::PhotoLayout(e)) => e.clone(),
                _ => panic!("PhotoLayout slot missing"),
            }
        })
        .unwrap();
    cx.run_until_parked();

    // 导入 2 张图并执行一次重排以形成撤销历史
    cx.update_window(handle, |_, window, cx| {
        pl_entity.update(cx, |p, cx| {
            p.import_paths(vec![img_a.clone(), img_b.clone()], window, cx);
        });
    })
    .unwrap();
    cx.run_until_parked();

    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        assert_eq!(pl_entity.read(cx).landscape.len(), 2);
        let first_before = pl_entity.read(cx).landscape[0].source_path.clone();
        pl_entity.update(cx, |p, cx| p.reorder_photo(0, 2, window, cx));
        let first_after = pl_entity.read(cx).landscape[0].source_path.clone();
        assert_ne!(first_after, first_before);

        // 1. 真实 Space 按下/抬起分发：触发 space_held 切换并屏蔽外壳快捷键
        window.key_down("space", false, cx);
        assert!(
            pl_entity.read(cx).space_held,
            "Space key_down 必须触发 PhotoLayoutPage.space_held"
        );
        window.key_up("space", cx);
        assert!(
            !pl_entity.read(cx).space_held,
            "Space key_up 必须复位 PhotoLayoutPage.space_held"
        );

        // 2. 真实 Ctrl+Z / Ctrl+Y 按键分发：必须执行撤销与重做
        window.press("ctrl-z", cx);
        assert_eq!(
            pl_entity.read(cx).landscape[0].source_path,
            first_before,
            "Ctrl+Z 必须通过真实键盘焦点分发触发撤销"
        );
        window.press("ctrl-y", cx);
        assert_eq!(
            pl_entity.read(cx).landscape[0].source_path,
            first_after,
            "Ctrl+Y 必须通过真实键盘焦点分发触发重做"
        );
    })
    .unwrap();

    let _ = std::fs::remove_dir_all(&root);
}
