#![allow(clippy::unwrap_used)]

use gpui_kit::test::TestWindowExt;
use gpui_kit::{
    App, AppContext as _, Bounds, Focusable as _, SharedString, TestAppContext, WindowBounds,
    WindowOptions, px, size,
};
use mt_app::app_state::AppState;
use mt_app::pages::{DOCK_ORDER, NAV_ORDER, PageId, PageSlot, SHORTCUT_ORDER};
use mt_app::shell::dock::compute_center_nav_layout;
use mt_app::shell::shortcuts::bind_shell_keys;
use mt_app::shell::toast::{ToastSeverity, ToastSpec};
use mt_app::shell::{AppShell, OverlayMode};

fn init_shell_app(cx: &mut App) {
    mt_ui::init(cx);
    bind_shell_keys(cx);
    cx.set_global(AppState::new_default());
    AppState::apply_appearance(cx);
}

#[gpui_kit::test]
async fn dock_and_sidebar_navigate_all_11_pages_without_recreating_entities(
    cx: &mut TestAppContext,
) {
    cx.update(init_shell_app);
    let (handle, shell) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(1280.0), px(800.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| AppShell::new(PageId::Home, window, cx)),
            )
        })
        .await
        .expect("open shell window");

    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);

        let home_instance = shell
            .read(cx)
            .page_slot(PageId::Home)
            .expect("home exists")
            .entity_id();

        // 通过顶栏坞访问前 10 个页面
        for &page in &DOCK_ORDER {
            let dock_id: SharedString = format!("Dock-{}", page.automation_id()).into();
            window.click(dock_id, cx);
            assert_eq!(shell.read(cx).active_page(), page);
            if let Some(PageSlot::Ingest(ingest)) = shell.read(cx).page_slot(page) {
                assert!(
                    !ingest.read(cx).base_dest_root.is_empty(),
                    "首次点击收卡台应加载目的地"
                );
            }
        }

        // 通过右侧齿轮访问设置页（第 11 页）
        window.click("TopBarSettingsButton", cx);
        assert_eq!(shell.read(cx).active_page(), PageId::Settings);

        // 打开侧边栏并遍历全部 11 个页面
        window.click("SidebarToggleButton", cx);
        assert!(shell.read(cx).sidebar_open());

        for &page in &NAV_ORDER {
            let side_id: SharedString = format!("Sidebar-{}", page.automation_id()).into();
            window.click(side_id, cx);
            assert_eq!(shell.read(cx).active_page(), page);
        }

        // 切走再回到首页，实体编号保持不变，证明没有重建页面实体
        let home_instance_after = shell
            .read(cx)
            .page_slot(PageId::Home)
            .expect("home exists")
            .entity_id();
        assert_eq!(home_instance, home_instance_after);
    })
    .unwrap();
}

#[gpui_kit::test]
async fn alt_shortcuts_follow_t10_order_and_respect_input_focus(cx: &mut TestAppContext) {
    cx.update(init_shell_app);
    let (handle, shell) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(1280.0), px(800.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| AppShell::new(PageId::Home, window, cx)),
            )
        })
        .await
        .expect("open shell window");

    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        let fh = shell.read(cx).focus_handle(cx);
        window.focus(&fh, cx);
        window.render_frame(cx);

        let keys = [
            "alt-1", "alt-2", "alt-3", "alt-4", "alt-5", "alt-6", "alt-7", "alt-8", "alt-9",
            "alt-0", "alt--",
        ];
        for (ix, key) in keys.iter().enumerate() {
            window.press(key, cx);
            assert_eq!(
                shell.read(cx).active_page(),
                SHORTCUT_ORDER[ix],
                "快捷键 {key} 应跳转到 {:?}",
                SHORTCUT_ORDER[ix]
            );
        }

        // 打开命令面板（输入框聚焦）后，Alt+1 不得触发切页，只有 Esc 可关浮层
        window.press("ctrl-k", cx);
        assert_eq!(shell.read(cx).overlay(), OverlayMode::Palette);

        let before = shell.read(cx).active_page();
        window.press("alt-1", cx);
        assert_eq!(shell.read(cx).active_page(), before);

        window.press("escape", cx);
        assert_eq!(shell.read(cx).overlay(), OverlayMode::None);
    })
    .unwrap();
}

#[gpui_kit::test]
async fn task_capsule_and_toast_queue_behave_per_spec(cx: &mut TestAppContext) {
    cx.update(init_shell_app);
    let (handle, shell) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(1280.0), px(800.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| AppShell::new(PageId::Home, window, cx)),
            )
        })
        .await
        .expect("open shell window");

    cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);

        // 1. 宽度阈值控制坞显示/隐藏
        assert!(!compute_center_nav_layout(800.0, 148.0, 494.0, 264.0, false).show_top_nav);
        assert!(compute_center_nav_layout(1180.0, 148.0, 494.0, 264.0, false).show_top_nav);

        // 2. 后台任务开始、进度、安装预留被拒、结束后胶囊消失
        let hub = cx.global::<AppState>().task_hub.clone();
        let task_handle = hub.begin(PageId::FormatConvert, "批量转换", true).unwrap();
        task_handle.report(Some(55.0), "进行中");
        assert!(hub.try_reserve_install().is_none());

        shell.update(cx, |s, cx| s.sync_tasks_now(cx));
        window.render_frame(cx);
        assert_eq!(shell.read(cx).cached_tasks().len(), 1);

        // 点任务胶囊跳转到任务所在页
        window.click("BackgroundTaskCapsule", cx);
        assert_eq!(shell.read(cx).active_page(), PageId::FormatConvert);

        drop(task_handle);
        shell.update(cx, |s, cx| s.sync_tasks_now(cx));
        window.render_frame(cx);
        assert!(shell.read(cx).cached_tasks().is_empty());
        assert!(hub.try_reserve_install().is_some());

        // 3. 连发 10 条 Toast，按序展示不重叠且错误描边级别保留
        shell.update(cx, |s, cx| {
            for i in 0..10 {
                let sev = if i == 0 {
                    ToastSeverity::Error
                } else {
                    ToastSeverity::Info
                };
                s.push_toast(ToastSpec::new(format!("提示 {i}"), sev), cx);
            }
        });
        window.render_frame(cx);
        assert_eq!(
            shell
                .read(cx)
                .current_toast()
                .map(|t| (t.message.clone(), t.severity)),
            Some(("提示 0".into(), ToastSeverity::Error))
        );
        shell.update(cx, |s, cx| s.advance_toast_now(cx));
        assert_eq!(
            shell.read(cx).current_toast().map(|t| t.message.clone()),
            Some("提示 1".into())
        );
    })
    .unwrap();
}
