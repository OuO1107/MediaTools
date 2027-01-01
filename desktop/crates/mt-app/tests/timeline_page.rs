#![allow(clippy::unwrap_used)]

use gpui_kit::test::TestWindowExt;
use gpui_kit::{
    App, AppContext as _, Bounds, TestAppContext, WindowBounds, WindowOptions, px, size,
};
use mt_app::app_state::AppState;
use mt_app::pages::timeline::page::{DetailFilter, DetailKind, DraftFilter, Outcome, TimelinePage};
use mt_app::pages::{NavParam, StudioPage};
use mt_app::shell::shortcuts::bind_shell_keys;
use mt_backend::{BackendError, FakeBackend};
use mt_contract::Operation as _;
use mt_contract::ops::names;
use mt_contract::timeline::{
    CommonWaveformRead, ParsedTimeline, ResolveConversionRun, ResolveDiscoveryScan,
    ResolveTimelineParse, TimelineClip,
};
use mt_platform::{FakeShellOps, PlatformBundle};
use serde_json::{Value, json};
use std::path::PathBuf;
use std::sync::Arc;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::time::Duration;

fn fresh_dir(tag: &str) -> PathBuf {
    let d = std::env::temp_dir().join(format!(
        "mt-timeline-{tag}-{}",
        uuid::Uuid::new_v4().simple()
    ));
    let _ = std::fs::create_dir_all(&d);
    d
}

fn init_app_with(backend: Arc<FakeBackend>, root: PathBuf, cx: &mut App) {
    mt_ui::init(cx);
    bind_shell_keys(cx);
    let platform = PlatformBundle::fake(root);
    cx.set_global(AppState::new_with_parts(backend, platform, None));
    AppState::apply_appearance(cx);
}

fn init_app_with_shell(
    backend: Arc<FakeBackend>,
    root: PathBuf,
    cx: &mut App,
) -> Arc<FakeShellOps> {
    mt_ui::init(cx);
    bind_shell_keys(cx);
    let shell = Arc::new(FakeShellOps::default());
    let mut platform = PlatformBundle::fake(root);
    platform.shell = shell.clone();
    cx.set_global(AppState::new_with_parts(backend, platform, None));
    AppState::apply_appearance(cx);
    shell
}

fn sample_timeline(fps: f64) -> Value {
    json!({
        "durationMicroseconds": 10_000_000i64,
        "fps": fps,
        "resolution": "1920x1080",
        "error": "",
        "note": "",
        "decryptComponent": "",
        "isSummaryOnly": false,
        "cachedClipCount": 10,
        "cachedFlagCount": 1,
        "cachedSpeedCount": 1,
        "cachedTransitionCount": 1,
        "cachedEffectCount": 1,
        "cachedKeyframeCount": 1,
        "hasExportableSegment": true,
        "clips": [
            {
                "lane": "T1",
                "start": 0.0,
                "duration": 1.0,
                "name": "标题",
                "waveform": [],
                "sourcePath": "",
                "sourceStart": 0.0
            },
            {
                "lane": "V5",
                "start": 0.0,
                "duration": 2.0,
                "name": "顶轨视频",
                "waveform": [],
                "sourcePath": "",
                "sourceStart": 0.0
            },
            {
                "lane": "V4",
                "start": 0.5,
                "duration": 2.0,
                "name": "叠加层",
                "waveform": [],
                "sourcePath": "",
                "sourceStart": 0.0
            },
            {
                "lane": "V3",
                "start": 1.0,
                "duration": 2.0,
                "name": "画中画",
                "waveform": [],
                "sourcePath": "",
                "sourceStart": 0.0
            },
            {
                "lane": "V2",
                "start": 0.0,
                "duration": 3.0,
                "name": "素材 B",
                "waveform": [],
                "sourcePath": "",
                "sourceStart": 0.0
            },
            {
                "lane": "V1",
                "start": 0.0,
                "duration": 5.0,
                "name": "主视频一",
                "waveform": [],
                "sourcePath": "",
                "sourceStart": 0.0
            },
            {
                "lane": "V1",
                "start": 5.0,
                "duration": 5.0,
                "name": "主视频二",
                "waveform": [],
                "sourcePath": "",
                "sourceStart": 0.0
            },
            {
                "lane": "A1",
                "start": 0.0,
                "duration": 4.0,
                "name": "人声",
                "waveform": [0.1, 0.4, 0.8, 0.5, 0.2, 0.9, 0.6, 0.3],
                "sourcePath": "C:\\media\\voice.wav",
                "sourceStart": 0.0
            },
            {
                "lane": "A2",
                "start": 0.0,
                "duration": 6.0,
                "name": "背景音乐",
                "waveform": [],
                "sourcePath": "C:\\media\\bgm.wav",
                "sourceStart": 0.0
            },
            {
                "lane": "A3",
                "start": 1.0,
                "duration": 3.0,
                "name": "音效一",
                "waveform": [],
                "sourcePath": "",
                "sourceStart": 0.0
            },
            {
                "lane": "A4",
                "start": 2.0,
                "duration": 3.0,
                "name": "音效二",
                "waveform": [],
                "sourcePath": "",
                "sourceStart": 0.0
            }
        ],
        "flags": [
            { "start": 2.0, "label": "变速开始" },
            { "start": 0.4, "label": "标记点" }
        ],
        "speeds": [
            {
                "lane": "V1",
                "start": 1.0,
                "duration": 1.0,
                "clipName": "主视频一",
                "speed": 2.0,
                "isCurve": false,
                "isReverse": false,
                "summary": "2 倍速"
            }
        ],
        "transitions": [
            {
                "lane": "V1",
                "start": 2.0,
                "duration": 0.5,
                "clipName": "主视频一",
                "name": "叠化",
                "summary": "0.5 秒"
            }
        ],
        "effects": [
            {
                "lane": "V2",
                "start": 3.0,
                "duration": 1.0,
                "clipName": "素材 B",
                "category": "滤镜",
                "name": "复古胶片",
                "summary": "强度 80%"
            }
        ],
        "keyframes": [
            {
                "lane": "V1",
                "start": 4.0,
                "duration": 0.5,
                "clipName": "主视频一",
                "propertyLabel": "不透明度",
                "summary": "100% → 0%"
            }
        ]
    })
}

fn setup_backend(root: &std::path::Path, alpha_path: &str, beta_path: &str) -> Arc<FakeBackend> {
    let root_owned = root.to_path_buf();
    let alpha_owned = alpha_path.to_string();
    let beta_owned = beta_path.to_string();
    let backend = Arc::new(FakeBackend::new());
    backend.on(names::SETTINGS_STORE_COMMIT, |req| {
        Ok(json!({ "json": req["candidateJson"] }))
    });
    backend.on(ResolveDiscoveryScan::NAME, move |_| {
        let root = &root_owned;
        let alpha_path = &alpha_owned;
        let beta_path = &beta_owned;
        Ok(json!({
            "reused": false,
            "log": "",
            "projects": [
                {
                    "name": "Alpha 工程",
                    "path": root.join("projects").join("alpha").to_string_lossy(),
                    "modifiedTicks": 1_700_000_000_000_000_000i64,
                    "drafts": [
                        {
                            "title": "Alpha 旅行日记",
                            "jsonPath": alpha_path,
                            "projectPath": root.join("projects").join("alpha").to_string_lossy(),
                            "parentTimelinePath": "",
                            "outputDirectory": root.join("out_alpha").to_string_lossy(),
                            "subtitle": "主时间线 · 1080p",
                            "isSubTimeline": false,
                            "modifiedTicks": 1_700_000_000_000_000_000i64
                        },
                        {
                            "title": "Beta 子时间线",
                            "jsonPath": beta_path,
                            "projectPath": root.join("projects").join("alpha").to_string_lossy(),
                            "parentTimelinePath": alpha_path,
                            "outputDirectory": root.join("out_beta").to_string_lossy(),
                            "subtitle": "子时间线",
                            "isSubTimeline": true,
                            "modifiedTicks": 1_699_000_000_000_000_000i64
                        }
                    ]
                }
            ]
        }))
    });
    backend.on(ResolveTimelineParse::NAME, |_| {
        Ok(json!({ "timeline": sample_timeline(29.97) }))
    });
    backend.on(CommonWaveformRead::NAME, |_| {
        Ok(json!({ "peaks": [0.2, 0.5, 0.9, 0.4] }))
    });
    backend
}

#[gpui_kit::test]
async fn timeline_page_renders_search_filter_timecode_and_advanced(cx: &mut TestAppContext) {
    let root = fresh_dir("ui");
    let alpha_dir = root.join("projects").join("alpha");
    let beta_dir = root.join("projects").join("beta");
    std::fs::create_dir_all(&alpha_dir).unwrap();
    std::fs::create_dir_all(&beta_dir).unwrap();
    let alpha_path = alpha_dir.join("draft_content.json");
    let beta_path = beta_dir.join("draft_content.json");
    std::fs::write(&alpha_path, "{}").unwrap();
    std::fs::write(&beta_path, "{}").unwrap();
    let alpha_s = alpha_path.to_string_lossy().into_owned();
    let beta_s = beta_path.to_string_lossy().into_owned();

    let backend = setup_backend(&root, &alpha_s, &beta_s);
    cx.update(|cx| init_app_with(backend.clone(), root.clone(), cx));
    let (handle, page) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(1280.0), px(900.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| TimelinePage::new(window, cx)),
            )
        })
        .await
        .unwrap();

    // 1. 首次进入隔离环境安全空返，不发扫描请求，不卡 UI
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        assert_eq!(page.read(cx).draft_tag(), "WAITING");
        page.update(cx, |p, cx| p.on_enter(None, window, cx));
        assert!(!page.read(cx).is_scanning);
        assert!(
            page.read(cx).scan_text.contains("未找到默认草稿目录"),
            "实际：{}",
            page.read(cx).scan_text
        );
        assert!(
            backend
                .calls()
                .into_iter()
                .all(|(op, _)| op != names::RESOLVE_DISCOVERY_SCAN),
            "无根目录时不得调用扫描后端"
        );
    })
    .unwrap();

    // 2. 指定根目录并扫描出草稿
    cx.update_window(handle, |_, window, cx| {
        let root_s = root.to_string_lossy().into_owned();
        page.update(cx, |p, cx| p.set_root_and_scan(&root_s, window, cx));
    })
    .unwrap();
    cx.run_until_parked();

    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        let p = page.read(cx);
        assert_eq!(p.drafts.len(), 2);
        assert_eq!(p.counts(), (2, 2, 0));
        assert!(p.scan_text.contains("2 个草稿"));
        assert!(!p.is_scanning);
        assert_eq!(p.filtered_drafts()[0].title, "Alpha 旅行日记");
        assert_eq!(p.filtered_drafts()[1].title, "Beta 子时间线");
        assert!(p.output_preview().contains("TimelineOutput"));

        // 搜索框筛选
        page.update(cx, |p, cx| p.set_query("Beta", window, cx));
        assert_eq!(page.read(cx).filtered_drafts().len(), 1);
        assert_eq!(page.read(cx).filtered_drafts()[0].title, "Beta 子时间线");
        page.update(cx, |p, cx| p.set_query("不存在", window, cx));
        assert!(page.read(cx).filtered_drafts().is_empty());
        page.update(cx, |p, cx| p.set_query("", window, cx));
        window.render_frame(cx);

        // 三态筛选切换
        window.click("TimelineFilterReady", cx);
        assert_eq!(page.read(cx).filter, DraftFilter::Ready);
        assert_eq!(page.read(cx).filtered_drafts().len(), 2);
        window.click("TimelineFilterFlags", cx);
        assert_eq!(page.read(cx).filter, DraftFilter::Flags);
        assert!(page.read(cx).filtered_drafts().is_empty());
        window.click("TimelineFilterAll", cx);
        assert_eq!(page.read(cx).filter, DraftFilter::All);
        assert_eq!(page.read(cx).filtered_drafts().len(), 2);

        // DF / NDF 分段切换
        assert_eq!(page.read(cx).timecode_mode, 0);
        window.render_frame(cx);
        window.click("TimelineNdfSegment", cx);
        assert_eq!(page.read(cx).timecode_mode, 1);
        window.render_frame(cx);
        window.click("TimelineDfSegment", cx);
        assert_eq!(page.read(cx).timecode_mode, 0);

        // 高级折叠区展开
        assert!(!page.read(cx).advanced_open);
        window.render_frame(cx);
        window.click("TimelineAdvancedToggle", cx);
        assert!(page.read(cx).advanced_open);
        window.render_frame(cx);
        assert!(page.read(cx).advanced_open);
        window.click("TimelineAdvancedToggle", cx);
        assert!(!page.read(cx).advanced_open);
        window.render_frame(cx);
        window.click("TimelineAdvancedToggle", cx);
        assert!(page.read(cx).advanced_open);

        // 3. 点击草稿行触发后台解析
        page.update(cx, |p, cx| {
            let path = alpha_path.to_string_lossy().into_owned();
            p.select_path(&path, window, cx);
        });
    })
    .unwrap();
    cx.run_until_parked();

    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        let p = page.read(cx);
        assert!(!p.is_parsing);
        assert!(p.timeline.is_some());
        assert_eq!(p.draft_tag(), "RESOLVE READY");
        assert_eq!(p.detail_summary(), "变速 1 · 转场 1 · 特效 1 · 关键帧 1");
        assert_eq!(p.cache.get(&alpha_s).map(|c| c.has_flags()), Some(true));
        assert_eq!(p.cache.get(&alpha_s).map(|c| c.clip_count), Some(11));
        // 解析后列表「有标记」筛出刚解析的草稿
        window.click("TimelineFilterFlags", cx);
        assert_eq!(page.read(cx).filtered_drafts().len(), 1);
        window.click("TimelineFilterAll", cx);
    })
    .unwrap();

    // 4. 非 29.97/59.94 帧率自动退回 NDF 并禁止 DF
    let root2 = fresh_dir("ui25");
    let d2_dir = root2.join("proj");
    std::fs::create_dir_all(&d2_dir).unwrap();
    let d2 = d2_dir.join("draft_content.json");
    std::fs::write(&d2, "{}").unwrap();
    let d2_s = d2.to_string_lossy().into_owned();
    let backend2 = Arc::new(FakeBackend::new());
    backend2.on(names::SETTINGS_STORE_COMMIT, |req| {
        Ok(json!({ "json": req["candidateJson"] }))
    });
    backend2.on(ResolveTimelineParse::NAME, |_| {
        Ok(json!({ "timeline": sample_timeline(25.0) }))
    });
    backend2.on(ResolveDiscoveryScan::NAME, {
        let d2_s = d2_s.clone();
        let root2 = root2.clone();
        move |_| {
            Ok(json!({
                "reused": false,
                "log": "",
                "projects": [{
                    "name": "工程",
                    "path": root2.join("proj").to_string_lossy(),
                    "modifiedTicks": 1,
                    "drafts": [{
                        "title": "25 帧草稿",
                        "jsonPath": d2_s,
                        "projectPath": root2.join("proj").to_string_lossy(),
                        "parentTimelinePath": "",
                        "outputDirectory": root2.join("out").to_string_lossy(),
                        "subtitle": "",
                        "isSubTimeline": false,
                        "modifiedTicks": 1
                    }]
                }]
            }))
        }
    });
    cx.update(|cx| init_app_with(backend2, root2.clone(), cx));
    let (handle2, page2) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(1280.0), px(900.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| TimelinePage::new(window, cx)),
            )
        })
        .await
        .unwrap();
    cx.update_window(handle2, |_, window, cx| {
        window.render_frame(cx);
        let root_s = root2.to_string_lossy().into_owned();
        page2.update(cx, |p, cx| p.set_root_and_scan(&root_s, window, cx));
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle2, |_, window, cx| {
        window.render_frame(cx);
        let path = d2.to_string_lossy().into_owned();
        page2.update(cx, |p, cx| p.select_path(&path, window, cx));
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle2, |_, window, cx| {
        window.render_frame(cx);
        let p = page2.read(cx);
        assert!(p.timeline.is_some());
        assert_eq!(p.timecode_mode, 1, "非 29.97 应自动使用 NDF");
        assert!(!p.df_allowed());
        let before = p.timecode_mode;
        window.click("TimelineDfSegment", cx);
        assert_eq!(page2.read(cx).timecode_mode, before);
        assert!(page2.read(cx).selected_draft.is_some());
    })
    .unwrap();

    let _ = std::fs::remove_dir_all(&root);
    let _ = std::fs::remove_dir_all(&root2);
}

#[gpui_kit::test]
async fn timeline_board_renders_multitrack_and_detail_filters(cx: &mut TestAppContext) {
    let root = fresh_dir("board");
    let proj = root.join("projects").join("alpha");
    std::fs::create_dir_all(&proj).unwrap();
    let alpha = proj.join("draft_content.json");
    let beta = proj.join("draft_content_beta.json");
    std::fs::write(&alpha, "{}").unwrap();
    std::fs::write(&beta, "{}").unwrap();
    let alpha_s = alpha.to_string_lossy().into_owned();
    let beta_s = beta.to_string_lossy().into_owned();

    let backend = setup_backend(&root, &alpha_s, &beta_s);
    cx.update(|cx| init_app_with(backend.clone(), root.clone(), cx));
    let (handle, page) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(1280.0), px(900.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| TimelinePage::new(window, cx)),
            )
        })
        .await
        .unwrap();

    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        let root_s = root.to_string_lossy().into_owned();
        page.update(cx, |p, cx| p.set_root_and_scan(&root_s, window, cx));
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        page.update(cx, |p, cx| {
            let path = alpha_s.clone();
            p.select_path(&path, window, cx);
        });
    })
    .unwrap();
    cx.run_until_parked();

    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        let p = page.read(cx);
        let tl = p.timeline.as_ref().expect("解析结果应到位");
        assert_eq!(tl.clips.len(), 11);
        assert_eq!(p.detail_counts(), (1, 1, 1, 1));
        assert_eq!(p.detail_summary(), "变速 1 · 转场 1 · 特效 1 · 关键帧 1");
        assert_eq!(p.detail_items().len(), 4);
        assert_eq!(p.detail_items()[0].kind, DetailKind::Speed);
        assert_eq!(p.detail_items()[0].title, "变速 x2.00");
        assert_eq!(p.detail_items()[1].kind, DetailKind::Transition);
        assert_eq!(p.detail_items()[1].title, "叠化");
        assert_eq!(p.detail_items()[2].kind, DetailKind::Effect);
        assert_eq!(p.detail_items()[2].title, "复古胶片");
        assert_eq!(p.detail_items()[3].kind, DetailKind::Keyframe);
        assert_eq!(p.detail_items()[3].title, "不透明度");

        // 多轨折叠：默认最多 8 条，隐藏 2 条；展开后显示全部 10 条
        assert_eq!(p.filtered_detail_items().len(), 4);
        assert!(!p.expanded_tracks);
        window.click("TimelineExpandTracksButton", cx);
        assert!(page.read(cx).expanded_tracks);
        window.render_frame(cx);
        window.click("TimelineExpandTracksButton", cx);
        assert!(!page.read(cx).expanded_tracks);

        // 详情筛选切换
        window.click("TimelineDetailFilterSpeed", cx);
        assert_eq!(page.read(cx).detail_filter, DetailFilter::Speed);
        assert_eq!(page.read(cx).filtered_detail_items().len(), 1);
        assert_eq!(
            page.read(cx).filtered_detail_items()[0].kind,
            DetailKind::Speed
        );
        window.click("TimelineDetailFilterTransition", cx);
        assert_eq!(page.read(cx).detail_filter, DetailFilter::Transition);
        assert_eq!(
            page.read(cx).filtered_detail_items()[0].kind,
            DetailKind::Transition
        );
        window.click("TimelineDetailFilterEffect", cx);
        assert_eq!(
            page.read(cx).filtered_detail_items()[0].kind,
            DetailKind::Effect
        );
        window.click("TimelineDetailFilterKeyframe", cx);
        assert_eq!(
            page.read(cx).filtered_detail_items()[0].kind,
            DetailKind::Keyframe
        );
        window.click("TimelineDetailFilterAll", cx);
        assert_eq!(page.read(cx).detail_filter, DetailFilter::All);
        assert_eq!(page.read(cx).filtered_detail_items().len(), 4);

        // 点击明细条目定位播放头
        let before_tc = page.read(cx).current_timecode();
        assert_eq!(before_tc, "01:00:00:00");
        window.render_frame(cx);
        window.click("TimelineDetailFilterTransition", cx);
        window.render_frame(cx);
        window.click("TimelineDetailItem-0", cx);
        let p = page.read(cx);
        assert!(
            (p.playhead_ratio - 0.2).abs() < 0.02,
            "实际：{}",
            p.playhead_ratio
        );
        assert_ne!(p.current_timecode(), "01:00:00:00");

        // 详情抽屉展开/收起
        assert!(page.read(cx).detail_open);
        window.render_frame(cx);
        window.click("TimelineDetailToggleButton", cx);
        assert!(!page.read(cx).detail_open);
        window.render_frame(cx);
        window.click("TimelineDetailToggleButton", cx);
        assert!(page.read(cx).detail_open);

        // 缩放按钮
        window.render_frame(cx);
        window.click("TimelineZoomIn", cx);
        assert!(page.read(cx).zoom > 1.0);
        window.render_frame(cx);
        window.click("TimelineZoomOut", cx);
        assert!((page.read(cx).zoom - 1.0).abs() < 1e-6);
    })
    .unwrap();

    // NavParam::Path 直达草稿
    let root3 = fresh_dir("nav");
    let proj3 = root3.join("p");
    std::fs::create_dir_all(&proj3).unwrap();
    let f3 = proj3.join("draft_content.json");
    std::fs::write(&f3, "{}").unwrap();
    let backend3 = setup_backend(&root3, &f3.to_string_lossy(), &f3.to_string_lossy());
    cx.update(|cx| init_app_with(backend3, root3.clone(), cx));
    let (handle3, page3) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(1280.0), px(900.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| TimelinePage::new(window, cx)),
            )
        })
        .await
        .unwrap();
    cx.update_window(handle3, |_, window, cx| {
        page3.update(cx, |p, cx| {
            p.on_enter(
                Some(NavParam::Path(f3.to_string_lossy().into_owned().into())),
                window,
                cx,
            );
        });
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle3, |_, window, cx| {
        window.render_frame(cx);
        let p = page3.read(cx);
        assert!(p.selected_path.is_some());
        assert!(p.timeline.is_some(), "NavParam::Path 应直接解析指定草稿");
        assert_eq!(
            p.selected_draft.as_ref().map(|d| d.title.as_str()),
            Some("draft_content")
        );
    })
    .unwrap();

    let _ = std::fs::remove_dir_all(&root);
    let _ = std::fs::remove_dir_all(&root3);
}

#[gpui_kit::test]
async fn timeline_conversion_success_cancel_copy_and_open_output(cx: &mut TestAppContext) {
    let root = fresh_dir("convert");
    let proj = root.join("projects").join("alpha");
    std::fs::create_dir_all(&proj).unwrap();
    let alpha = proj.join("draft_content.json");
    let beta = proj.join("draft_content_beta.json");
    std::fs::write(&alpha, "{}").unwrap();
    std::fs::write(&beta, "{}").unwrap();
    let alpha_s = alpha.to_string_lossy().into_owned();
    let beta_s = beta.to_string_lossy().into_owned();
    let out_dir = root.join("TimelineOutput");
    let out_dir_s = out_dir.to_string_lossy().into_owned();

    let backend = setup_backend(&root, &alpha_s, &beta_s);
    // 覆盖转换处理器
    let mode = Arc::new(AtomicUsize::new(0)); // 0=成功 1=取消 2=失败
    {
        let mode_c = mode.clone();
        let out_c = out_dir_s.clone();
        backend.on(ResolveConversionRun::NAME, move |req| {
            match mode_c.load(Ordering::SeqCst) {
                0 => Ok(json!({
                    "outputDirectory": out_c,
                    "summaryPath": format!("{}\\summary.json", out_c),
                    "message": "已生成达芬奇 XML",
                    "completionDelivered": true,
                    "summary": {}
                })),
                1 => {
                    std::thread::sleep(Duration::from_millis(260));
                    let _ = req;
                    Err(BackendError::Cancelled { partial: None })
                }
                _ => Err(BackendError::Failed {
                    message: "磁盘空间不足".into(),
                    partial: None,
                }),
            }
        });
    }

    let shell_ops = cx.update(|cx| init_app_with_shell(backend.clone(), root.clone(), cx));
    let (handle, page) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(1280.0), px(900.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| TimelinePage::new(window, cx)),
            )
        })
        .await
        .unwrap();

    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        let root_s = root.to_string_lossy().into_owned();
        page.update(cx, |p, cx| p.set_root_and_scan(&root_s, window, cx));
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        page.update(cx, |p, cx| {
            let path = alpha_s.clone();
            p.select_path(&path, window, cx);
        });
    })
    .unwrap();
    cx.run_until_parked();

    // 1. 成功转换
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        assert!(page.read(cx).timeline.is_some());
        assert_eq!(page.read(cx).output_preview(), out_dir_s);
        assert!(page.read(cx).done_output_path.is_none());
        window.click("TimelineConvertButton", cx);
        assert!(page.read(cx).is_converting);
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        let p = page.read(cx);
        assert!(!p.is_converting);
        assert!(!p.is_cancelling);
        assert_eq!(p.last_outcome, Some(Outcome::Success));
        assert_eq!(p.draft_tag(), "RESOLVE READY");
        assert_eq!(p.progress, Some(100.0));
        assert_eq!(p.done_output_path.as_deref(), Some(out_dir_s.as_str()));
        assert!(p.status_text.contains("已生成达芬奇 XML"));
        let calls = backend.calls();
        let conv: Vec<_> = calls
            .iter()
            .filter(|(op, _)| op == ResolveConversionRun::NAME)
            .collect();
        assert_eq!(conv.len(), 1);
        assert_eq!(p.timecode_mode, 0, "29.97 fps 默认使用 DF");
        assert_eq!(conv[0].1["outputTypes"], "audio_df");
        assert_eq!(conv[0].1["outputDirectory"], out_dir_s);
        assert_eq!(conv[0].1["inputPath"], alpha_s);
        assert!(conv[0].1["ffprobePath"].is_string());
        // 打开输出目录
        window.click("TimelineDoneOpenOutputButton", cx);
        // 复制输出路径
        window.click("TimelineCopyOutputButton", cx);
    })
    .unwrap();
    cx.update(|cx| {
        let clip = cx.read_from_clipboard().and_then(|c| c.text());
        assert_eq!(clip.as_deref(), Some(out_dir_s.as_str()));
    });
    {
        let opened = shell_ops.opened_folders.lock().unwrap();
        assert!(
            opened.iter().any(|p| p == std::path::Path::new(&out_dir_s)),
            "点击「打开输出目录」应调用系统打开目录"
        );
    }

    // 2. 取消转换
    mode.store(1, Ordering::SeqCst);
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        window.click("TimelineConvertButton", cx);
        assert!(page.read(cx).is_converting);
        window.render_frame(cx);
        window.click("TimelineCancelButton", cx);
        assert!(page.read(cx).is_cancelling);
        assert!(page.read(cx).cancel_requested);
        assert!(page.read(cx).status_text.contains("取消"));
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        let p = page.read(cx);
        assert!(!p.is_converting);
        assert!(!p.is_cancelling);
        assert_eq!(p.last_outcome, Some(Outcome::Cancelled));
        assert_eq!(p.draft_tag(), "CANCELLED");
        assert_eq!(p.status_text, "已取消转换");
        assert!(p.done_output_path.is_none());
    })
    .unwrap();

    // 3. 失败转换
    mode.store(2, Ordering::SeqCst);
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        window.click("TimelineConvertButton", cx);
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        let p = page.read(cx);
        assert!(!p.is_converting);
        assert_eq!(p.last_outcome, Some(Outcome::Failed));
        assert_eq!(p.draft_tag(), "FAILED");
        assert!(p.status_text.contains("磁盘空间不足"));
        assert!(p.done_output_path.is_none());
    })
    .unwrap();

    let _ = std::fs::remove_dir_all(&root);
}

#[gpui_kit::test]
async fn timeline_parse_cancel_and_rescan_clears_failed_state(cx: &mut TestAppContext) {
    let root = fresh_dir("cancel-rescan");
    let proj = root.join("projects").join("alpha");
    std::fs::create_dir_all(&proj).unwrap();
    let alpha_path = proj.join("draft_content.json");
    let beta_path = proj.join("draft_content_beta.json");
    std::fs::write(&alpha_path, "{}").unwrap();
    std::fs::write(&beta_path, "{}").unwrap();
    let alpha_s = alpha_path.to_string_lossy().into_owned();
    let beta_s = beta_path.to_string_lossy().into_owned();

    let backend = setup_backend(&root, &alpha_s, &beta_s);
    // 0 = 解析失败；1 = 解析成功
    let mode = Arc::new(AtomicUsize::new(0));
    {
        let mode_c = mode.clone();
        backend.on(ResolveTimelineParse::NAME, move |_| {
            if mode_c.load(Ordering::SeqCst) == 0 {
                Err(BackendError::Failed {
                    message: "测试解析失败".into(),
                    partial: None,
                })
            } else {
                Ok(json!({ "timeline": sample_timeline(29.97) }))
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
                        size(px(1280.0), px(900.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| TimelinePage::new(window, cx)),
            )
        })
        .await
        .unwrap();

    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        assert_eq!(page.read(cx).effective_duration(), 0.0);
        let root_s = root.to_string_lossy().into_owned();
        page.update(cx, |p, cx| p.set_root_and_scan(&root_s, window, cx));
    })
    .unwrap();
    cx.run_until_parked();

    // 解析失败后出现 FAILED 状态
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        let path = alpha_s.clone();
        page.update(cx, |p, cx| p.select_path(&path, window, cx));
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        let p = page.read(cx);
        assert!(p.parse_error.is_some());
        assert_eq!(p.cache.get(&alpha_s).map(|c| c.ready), Some(false));
        assert_eq!(p.draft_tag(), "FAILED");
    })
    .unwrap();

    // 重新发现草稿应清掉陈旧 FAILED 缓存与标题状态，并给出可见反馈
    cx.update_window(handle, |_, window, cx| {
        page.update(cx, |p, cx| p.refresh_scan(true, window, cx));
        let p = page.read(cx);
        assert!(p.is_scanning);
        assert!(p.scan_text.contains("正在扫描"));
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        let p = page.read(cx);
        assert!(!p.is_scanning);
        assert!(p.scan_text.contains("2 个草稿"));
        assert!(p.status_text.contains("已刷新草稿列表"));
        assert!(p.parse_error.is_none());
        assert!(p.last_outcome.is_none());
        assert!(p.result_notice.is_none());
        assert!(!p.cache.contains_key(&alpha_s));
        assert_ne!(p.draft_tag(), "FAILED");
        assert_eq!(p.draft_tag(), "WAITING");
    })
    .unwrap();

    // 解析中取消应立即恢复控件，并忽略迟到的解析结果
    mode.store(1, Ordering::SeqCst);
    cx.update_window(handle, |_, window, cx| {
        let path = alpha_s.clone();
        page.update(cx, |p, cx| p.select_path(&path, window, cx));
        assert!(page.read(cx).is_parsing);
        page.update(cx, |p, cx| p.cancel_conversion(cx));
        let p = page.read(cx);
        assert!(!p.is_parsing);
        assert!(p.timeline.is_none());
        assert!(p.parse_error.is_none());
        assert_eq!(p.status_text, "已取消解析");
        window.render_frame(cx);
        assert!(
            window.try_find("TimelineOperationProgress").is_none(),
            "取消后不应渲染不定态进度线"
        );
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        let p = page.read(cx);
        assert!(p.timeline.is_none());
        assert!(!p.is_parsing);
        assert_eq!(p.status_text, "已取消解析");
        assert_eq!(p.draft_tag(), "WAITING");
    })
    .unwrap();

    let _ = std::fs::remove_dir_all(&root);
}

#[gpui_kit::test]
async fn timeline_large_draft_board_renders_without_expanding_every_clip(cx: &mut TestAppContext) {
    let root = fresh_dir("large-board");
    let backend = Arc::new(FakeBackend::new());
    cx.update(|cx| init_app_with(backend, root.clone(), cx));
    let (handle, page) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(1280.0), px(900.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| TimelinePage::new(window, cx)),
            )
        })
        .await
        .unwrap();

    cx.update_window(handle, |_, window, cx| {
        let mut clips = Vec::with_capacity(5_000);
        for i in 0..5_000 {
            clips.push(TimelineClip {
                lane: "V1".into(),
                start: i as f64 * 0.1,
                duration: 0.1,
                name: format!("片段 {i}"),
                ..Default::default()
            });
        }
        let timeline = ParsedTimeline {
            duration_microseconds: 500_000_000,
            fps: 30.0,
            resolution: "1920×1080".into(),
            clips,
            ..Default::default()
        };
        page.update(cx, |p, cx| {
            p.timeline = Some(timeline);
            p.is_parsing = false;
            p.detail_open = false;
            cx.notify();
        });
        window.render_frame(cx);
        assert!(window.try_find("TimelineBoard").is_some());
        assert_eq!(page.read(cx).timeline.as_ref().unwrap().clips.len(), 5_000);
    })
    .unwrap();

    let _ = std::fs::remove_dir_all(&root);
}
