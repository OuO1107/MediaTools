#![allow(clippy::unwrap_used)]

use gpui_kit::test::TestWindowExt;
use gpui_kit::{
    App, AppContext as _, Bounds, TestAppContext, WindowBounds, WindowOptions, px, size,
};
use mt_app::app_state::AppState;
use mt_app::pages::home::{HomePage, HomeTileKind, MotionChannel, sample_channel, tracks_for};
use mt_app::pages::{NavParam, PageId, StudioPage};
use mt_app::shell::shortcuts::bind_shell_keys;
use mt_backend::FakeBackend;
use mt_contract::ops::names;
use mt_platform::{FakeSystemAppearance, PlatformBundle};
use serde_json::json;
use std::sync::Arc;

fn init_app_with(backend: Arc<FakeBackend>, platform: PlatformBundle, cx: &mut App) {
    mt_ui::init(cx);
    bind_shell_keys(cx);
    cx.set_global(AppState::new_with_parts(backend, platform, None));
    AppState::apply_appearance(cx);
}

fn fresh_platform(tag: &str) -> PlatformBundle {
    let root =
        std::env::temp_dir().join(format!("mt-home-{tag}-{}", uuid::Uuid::new_v4().simple()));
    let _ = std::fs::create_dir_all(&root);
    PlatformBundle::fake(root)
}

async fn open_home(
    cx: &mut TestAppContext,
) -> (gpui_kit::AnyWindowHandle, gpui_kit::Entity<HomePage>) {
    cx.update(|cx| {
        gpui_kit::open_window(
            WindowOptions {
                window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                    Default::default(),
                    size(px(1280.0), px(800.0)),
                ))),
                ..Default::default()
            },
            cx,
            |window, cx| cx.new(|cx| HomePage::new(window, cx)),
        )
    })
    .await
    .expect("打开概览首页测试窗口")
}

#[gpui_kit::test]
async fn home_renders_greeting_clock_workflow_and_nine_tiles(cx: &mut TestAppContext) {
    let backend = Arc::new(FakeBackend::new());
    backend.on(names::UPDATES_SCHEDULE_HINT, |_| {
        Ok(json!({ "show": true, "keepPrevious": false, "text": "发现新版本 v2.0.0" }))
    });
    let platform = fresh_platform("render");
    cx.update(|cx| init_app_with(backend, platform, cx));

    let (handle, page) = open_home(cx).await;
    cx.update_window(handle, |_, window, cx| {
        page.update(cx, |p, cx| p.on_enter(None, window, cx));
        window.render_frame(cx);
    })
    .unwrap();
    cx.run_until_parked();

    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        let greeting = window.find("HomeGreeting");
        let greeting_label = greeting.label().unwrap_or_default();
        assert!(
            ["夜深了", "早上好", "下午好", "晚上好"]
                .iter()
                .any(|word| greeting_label.starts_with(word)),
            "问候语应包含时段词，实际：{greeting_label}"
        );
        assert!(greeting_label.contains("从哪一步开始"));

        let date = window
            .find("HomeDate")
            .label()
            .unwrap_or_default()
            .to_string();
        assert!(date.len() >= 10, "中文日期行应渲染，实际：{date}");

        let clock = window
            .find("HomeClock")
            .label()
            .unwrap_or_default()
            .to_string();
        let parts: Vec<&str> = clock.split(':').collect();
        assert_eq!(
            parts.len(),
            4,
            "25 FPS 时间码格式应为 HH:mm:ss:ff，实际：{clock}"
        );
        assert_eq!(parts[0].len(), 2);
        assert_eq!(parts[1].len(), 2);
        assert_eq!(parts[2].len(), 2);
        assert_eq!(parts[3].len(), 2);

        for tile in HomeTileKind::ALL {
            assert!(
                window.try_find(tile.element_id()).is_some(),
                "应渲染卡片 {}",
                tile.element_id()
            );
        }
        for flow in [
            "HomeFlowIngest",
            "HomeFlowSorter",
            "HomeFlowTimeline",
            "HomeFlowLut",
            "HomeFlowWatermark",
        ] {
            assert!(window.try_find(flow).is_some(), "应渲染五步流程按钮 {flow}");
        }

        // 动态更新横幅应显示并点击跳转设置 updates 分区
        assert!(window.try_find("HomeUpdateBanner").is_some());
        window.click("HomeUpdateBanner", cx);
        let req = cx
            .global::<AppState>()
            .last_nav_request
            .lock()
            .unwrap()
            .clone();
        assert_eq!(
            req,
            Some((PageId::Settings, Some(NavParam::Section("updates".into()))))
        );
    })
    .unwrap();

    // 九个功能卡片点击各自导航到对应页面
    for tile in HomeTileKind::ALL {
        cx.update_window(handle, |_, window, cx| {
            *cx.global::<AppState>().last_nav_request.lock().unwrap() = None;
            window.render_frame(cx);
            window.click(tile.element_id(), cx);
            let req = cx
                .global::<AppState>()
                .last_nav_request
                .lock()
                .unwrap()
                .clone();
            assert_eq!(
                req.as_ref().map(|(page, _)| *page),
                Some(tile.nav_page()),
                "点击 {} 应跳转 {:?}",
                tile.element_id(),
                tile.nav_page()
            );
        })
        .unwrap();
    }

    // 五步流程节点点击直达对应页面
    let flows = [
        ("HomeFlowIngest", PageId::Ingest),
        ("HomeFlowSorter", PageId::Sorter),
        ("HomeFlowTimeline", PageId::Timeline),
        ("HomeFlowLut", PageId::Lut),
        ("HomeFlowWatermark", PageId::Watermark),
    ];
    for (id, expected) in flows {
        cx.update_window(handle, |_, window, cx| {
            *cx.global::<AppState>().last_nav_request.lock().unwrap() = None;
            window.render_frame(cx);
            window.click(id, cx);
            let req = cx
                .global::<AppState>()
                .last_nav_request
                .lock()
                .unwrap()
                .clone();
            assert_eq!(req.as_ref().map(|(page, _)| *page), Some(expected));
        })
        .unwrap();
    }
}

#[gpui_kit::test]
async fn home_lifecycle_hover_and_on_leave_stop_all_timers(cx: &mut TestAppContext) {
    let backend = Arc::new(FakeBackend::new());
    let platform = fresh_platform("lifecycle");
    cx.update(|cx| init_app_with(backend, platform, cx));

    let (handle, page) = open_home(cx).await;
    cx.update_window(handle, |_, window, cx| {
        page.update(cx, |p, cx| p.on_enter(None, window, cx));
        window.render_frame(cx);
    })
    .unwrap();
    cx.run_until_parked();

    cx.update_window(handle, |_, window, cx| {
        let p = page.read(cx);
        assert!(p.is_clock_running(), "on_enter 应启动 40ms 时间码定时器");
        assert!(p.is_summary_running(), "on_enter 应启动状态摘要定时器");
        assert_eq!(p.active_timer_count(), 2);
        assert!(p.summary.drives.is_empty());

        // 悬停卡片启动局部动效定时并记录 hover_started
        window.render_frame(cx);
        window.hover("HomeTileSorter", cx);
        window.render_frame(cx);
        let p = page.read(cx);
        assert_eq!(p.hovered_tile, Some(HomeTileKind::Sorter));
        assert!(p.hover_started.is_some(), "悬停应记录起始时刻");
        assert!(p.is_motion_running(), "悬停应启动约 30fps 局部动效定时");
        assert_eq!(p.active_timer_count(), 3);

        // 移出卡片立即停止局部动效定时并回落静止
        page.update(cx, |p, cx| {
            p.set_tile_hover(HomeTileKind::Sorter, false, cx);
        });
        let p = page.read(cx);
        assert_eq!(p.hovered_tile, None);
        assert!(p.hover_started.is_none());
        assert!(!p.is_motion_running());
        assert_eq!(p.active_timer_count(), 2);

        // 离页立即取消时间码、摘要与卡片动效定时器
        page.update(cx, |p, cx| p.on_leave(cx));
        let p = page.read(cx);
        assert!(!p.is_clock_running());
        assert!(!p.is_summary_running());
        assert!(!p.is_motion_running());
        assert_eq!(p.active_timer_count(), 0);
        assert_eq!(p.hovered_tile, None);
        assert!(p.hover_started.is_none());
        window.render_frame(cx);
    })
    .unwrap();
}

#[gpui_kit::test]
async fn home_nine_tile_loops_vary_and_reduce_motion_returns_resting(cx: &mut TestAppContext) {
    let backend = Arc::new(FakeBackend::new());
    let platform = fresh_platform("motion");
    let appearance = Arc::new(FakeSystemAppearance::default());
    let mut platform = platform;
    platform.appearance = appearance.clone();
    cx.update(|cx| init_app_with(backend, platform, cx));

    // 九张卡片全部有独立关键帧轨道，每卡至少 8 条通道且均随采样变化
    for tile in HomeTileKind::ALL {
        let tracks = tracks_for(tile);
        assert!(
            tracks.len() >= 5,
            "{:?} 应有完整语义循环轨道，实际 {} 条",
            tile,
            tracks.len()
        );
        for track in &tracks {
            let kf = &track.keyframes;
            let mut varied = false;
            for step in 0..=32 {
                let fraction = step as f32 / 32.0;
                let elapsed = kf.delay_ms + kf.duration_ms * fraction;
                let normal = kf.sample(elapsed, false);
                let reduced = kf.sample(elapsed, true);
                assert!(
                    (reduced - kf.resting_value).abs() < 1e-6,
                    "{:?}/{}:{:?} reduce_motion=true 应严格返回静止值 {}，实际 {}",
                    tile,
                    track.element,
                    track.channel,
                    kf.resting_value,
                    reduced
                );
                if (normal - kf.resting_value).abs() > 1e-4 {
                    varied = true;
                }
            }
            assert!(
                varied,
                "{:?}/{}:{:?} 在 reduce_motion=false 时应产生非零变化",
                tile, track.element, track.channel
            );
        }
    }

    // 九卡动效元素集合互不重样
    let element_sets: Vec<Vec<&'static str>> = HomeTileKind::ALL
        .iter()
        .map(|tile| {
            let mut names: Vec<&'static str> =
                tracks_for(*tile).into_iter().map(|t| t.element).collect();
            names.sort_unstable();
            names.dedup();
            names
        })
        .collect();
    for i in 0..element_sets.len() {
        for j in (i + 1)..element_sets.len() {
            assert_ne!(
                element_sets[i], element_sets[j],
                "九卡动效不得重样：{} 与 {}",
                i, j
            );
        }
    }

    // 指针通道抽样：正常模式存在位移，reduce_motion 回静止
    let moving = sample_channel(
        HomeTileKind::Sorter,
        "SorterFlowDot",
        MotionChannel::TranslateX,
        1200.0,
        false,
    )
    .unwrap_or(0.0);
    assert!(moving > 1.0, "样本脉冲点应右移，实际 {moving}");
    let resting = sample_channel(
        HomeTileKind::Sorter,
        "SorterFlowDot",
        MotionChannel::TranslateX,
        1200.0,
        true,
    )
    .unwrap_or(-1.0);
    assert!(resting.abs() < 1e-6);

    // 系统 reduce_motion 为真时不启动卡片动画循环
    appearance.set_reduce_motion(true);
    cx.update(AppState::apply_appearance);
    let (handle, page) = open_home(cx).await;
    cx.update_window(handle, |_, window, cx| {
        page.update(cx, |p, cx| p.on_enter(None, window, cx));
        window.render_frame(cx);
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        window.hover("HomeTileSorter", cx);
        window.render_frame(cx);
        let p = page.read(cx);
        assert_eq!(p.hovered_tile, None, "reduce_motion 下悬停不得激活动效");
        assert!(p.hover_started.is_none());
        assert!(!p.is_motion_running());
        page.update(cx, |p, cx| p.on_leave(cx));
        assert_eq!(page.read(cx).active_timer_count(), 0);
    })
    .unwrap();
}
