#![allow(clippy::unwrap_used)]

use gpui_kit::test::TestWindowExt;
use gpui_kit::{
    AnyWindowHandle, App, AppContext as _, Bounds, Entity, TestAppContext, WindowBounds,
    WindowOptions, px, size,
};
use mt_app::app_state::AppState;
use mt_app::pages::asset_parser::AssetParserPage;
use mt_app::pages::asset_parser::page::{ParserFilter, media_download_key};
use mt_app::shell::shortcuts::bind_shell_keys;
use mt_backend::FakeBackend;
use mt_contract::ops::names;
use mt_contract::parser::ParserMediaItem;
use mt_platform::{FakeHttpClient, FakeShellOps, PlatformBundle};
use mt_services::ParserHistoryEntry;
use serde_json::json;
use std::path::PathBuf;
use std::sync::Arc;

fn fresh_dir(tag: &str) -> PathBuf {
    let d = std::env::temp_dir().join(format!("mt-parser-{tag}-{}", uuid::Uuid::new_v4().simple()));
    let _ = std::fs::create_dir_all(&d);
    d
}

fn init_app(backend: Arc<FakeBackend>, platform: PlatformBundle, cx: &mut App) {
    mt_ui::init(cx);
    bind_shell_keys(cx);
    cx.set_global(AppState::new_with_parts(backend, platform, None));
    AppState::apply_appearance(cx);
}

async fn open_page(cx: &mut TestAppContext) -> (Entity<AssetParserPage>, AnyWindowHandle) {
    let (window_handle, entity) = cx
        .update(|cx| {
            gpui_kit::open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        Default::default(),
                        size(px(1400.0), px(1100.0)),
                    ))),
                    ..Default::default()
                },
                cx,
                |window, cx| cx.new(|cx| AssetParserPage::new(window, cx)),
            )
        })
        .await
        .expect("打开测试窗口");
    cx.run_until_parked();
    let _ = cx.update_window(window_handle, |_, window, cx| window.render_frame(cx));
    (entity, window_handle)
}

fn sample_item(
    group_key: &str,
    name: &str,
    url: &str,
    media_type: &str,
    quality: &str,
) -> ParserMediaItem {
    ParserMediaItem {
        group_key: group_key.to_string(),
        cover_group_id: None,
        cover_group_scope: None,
        name: name.to_string(),
        url: url.to_string(),
        thumbnail_url: String::new(),
        media_type: media_type.to_string(),
        quality: quality.to_string(),
        bitrate: String::new(),
        format: "mp4".to_string(),
        size: String::new(),
        id: None,
    }
}

fn sample_entry(id: &str) -> ParserHistoryEntry {
    ParserHistoryEntry {
        id: id.to_string(),
        created_at: "2026-12-31_12-00-00".to_string(),
        original_link: "https://v.douyin.com/sample/".to_string(),
        source: "parse-video".to_string(),
        title: "示例作品".to_string(),
        text: "示例文案".to_string(),
        additional_info: String::new(),
        summary: "parse-video 解析完成".to_string(),
        status: "解析完成".to_string(),
        thumbnail_cache_file: String::new(),
        used_image_fallback: false,
        media_items: vec![
            sample_item(
                "video-group",
                "示例视频",
                "https://cdn.example.com/video-1080.mp4",
                "视频",
                "1080p",
            ),
            sample_item(
                "video-group",
                "示例视频",
                "https://cdn.example.com/video-720.mp4",
                "视频",
                "720p",
            ),
            sample_item(
                "image-a",
                "图片一",
                "https://cdn.example.com/a.jpg",
                "图片",
                "原图",
            ),
            sample_item(
                "image-b",
                "图片二",
                "https://cdn.example.com/b.jpg",
                "图片",
                "原图",
            ),
            sample_item(
                "audio-a",
                "音频一",
                "https://cdn.example.com/a.mp3",
                "音频",
                "320k",
            ),
        ],
        ..Default::default()
    }
}

#[gpui_kit::test]
async fn asset_parser_page_renders_sources_persist_and_auto_targets(cx: &mut TestAppContext) {
    let root = fresh_dir("render");
    let backend = Arc::new(FakeBackend::new());
    let platform = PlatformBundle::fake(root.clone());
    cx.update(|cx| init_app(backend, platform, cx));
    let (page, handle) = open_page(cx).await;

    let _ = cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        assert!(window.try_find("AssetParserPage").is_some());
        assert!(window.try_find("AssetParserLinksInput").is_some());
        assert!(window.try_find("AssetParserPaste").is_some());
        assert!(window.try_find("AssetParserParse").is_some());
        assert!(window.try_find("AssetParserStopParse").is_some());
        assert!(window.try_find("AssetParserClear").is_some());
        assert!(window.try_find("AssetParserOpenSettings").is_some());
        assert!(window.try_find("ParserSourceParseVideo").is_some());
        assert!(window.try_find("ParserSourceFlyparse").is_some());
        assert!(window.try_find("ParserModeManual").is_some());
        assert!(window.try_find("ParserModeAuto").is_some());
        assert!(window.try_find("AssetParserDownloadDirectory").is_some());
        assert!(window.try_find("AssetParserChooseDirectory").is_some());
        assert!(window.try_find("ParserSupportedPlatforms").is_some());
        assert!(window.try_find("AssetParserInlineHistoryCard").is_some());
        assert!(window.try_find("AssetParserInlineRefreshHistory").is_some());
        // 手动模式不显示自动下载目标栏。
        assert!(window.try_find("ParserAutoTargetsBar").is_none());
        // 默认 parse-video 解析源无需账号提示条。
        assert!(window.try_find("AssetParserAccountBar").is_none());
    });

    // 切到 flyparse：严格记录用户选择，出现账号提示条，并持久化。
    let _ = cx.update_window(handle, |_, window, cx| {
        window.click("ParserSourceFlyparse", cx);
        window.render_frame(cx);
        assert_eq!(page.read(cx).parse_source, "flyparse");
        assert!(window.try_find("AssetParserAccountBar").is_some());
        assert!(window.try_find("ParserAutoTargetsBar").is_none());
    });
    cx.update(|cx| {
        let stored = cx.global::<AppState>().parser.load_local_store();
        assert_eq!(stored.options.parse_source, "flyparse");
    });

    // 切到自动模式：显示目标复选栏，勾选状态持久化。
    let _ = cx.update_window(handle, |_, window, cx| {
        window.click("ParserModeAuto", cx);
        window.render_frame(cx);
        assert!(window.try_find("ParserAutoTargetsBar").is_some());
        assert!(window.try_find("ParserAutoAudio").is_some());
        assert!(window.try_find("ParserAutoVideo").is_some());
        assert!(window.try_find("ParserAutoImage").is_some());
        assert!(window.try_find("ParserAutoText").is_some());
        assert!(!page.read(cx).auto_text);
        window.click("ParserAutoText", cx);
        window.render_frame(cx);
        assert!(page.read(cx).auto_text);
    });
    cx.update(|cx| {
        let stored = cx.global::<AppState>().parser.load_local_store();
        assert_eq!(stored.options.download_mode, "automatic");
        assert!(stored.options.auto_download_text);
    });

    // 切回手动模式：目标栏隐藏并持久化。
    let _ = cx.update_window(handle, |_, window, cx| {
        window.click("ParserModeManual", cx);
        window.render_frame(cx);
        assert!(window.try_find("ParserAutoTargetsBar").is_none());
        assert_eq!(page.read(cx).download_mode, "manual");
    });

    // 解析源严格按用户选择执行：flyparse 未登录时失败也不自动切到 parse-video。
    let _ = cx.update_window(handle, |_, window, cx| {
        let input = page.read(cx).links_input.clone();
        input.update(cx, |state, cx| {
            state.set_value("https://v.douyin.com/abc123/", window, cx);
        });
        page.update(cx, |page, cx| {
            page.start_parse(window, cx);
        });
    });
    cx.run_until_parked();
    cx.run_until_parked();
    let _ = cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        assert_eq!(page.read(cx).parse_source, "flyparse");
        let page_ref = page.read(cx);
        assert!(!page_ref.is_parsing);
        let latest = page_ref.history.first().expect("失败历史应入库");
        assert_eq!(latest.source, "flyparse");
        assert_eq!(latest.status, "解析失败");
        assert_eq!(latest.original_link, "https://v.douyin.com/abc123/");
    });

    // 手动切回 parse-video 后持久化。
    let _ = cx.update_window(handle, |_, window, cx| {
        window.click("ParserSourceParseVideo", cx);
    });
    cx.update(|cx| {
        let stored = cx.global::<AppState>().parser.load_local_store();
        assert_eq!(stored.options.parse_source, "parse-video");
        assert_eq!(stored.history.len(), 1);
        assert_eq!(stored.history[0].source, "flyparse");
    });
    let _ = root;
}

#[gpui_kit::test]
async fn asset_parser_filters_quick_select_and_history_persist(cx: &mut TestAppContext) {
    let root = fresh_dir("results");
    let backend = Arc::new(FakeBackend::new());
    let platform = PlatformBundle::fake(root.clone());
    cx.update(|cx| init_app(backend, platform, cx));
    let (page, handle) = open_page(cx).await;

    let entry = sample_entry("history-1");
    cx.update(|cx| {
        page.update(cx, |page, cx| {
            page.push_history_entry(entry.clone(), cx);
            page.display_entry(&entry, false, cx);
        });
    });

    let _ = cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        // 结果区与卡片控件存在。
        assert!(window.try_find("AssetParserResults").is_some());
        assert!(window.try_find("AssetParserNewParse").is_some());
        assert!(window.try_find("AssetParserDownloadSelected").is_some());
        assert_eq!(window.find_all("ParserMediaSelect").len(), 4);
        // 仅视频分组有多档清晰度，显示清晰度选择。
        assert_eq!(window.find_all("ParserMediaQuality").len(), 1);
        assert_eq!(window.find_all("ParserMediaCopyLink").len(), 4);
        assert_eq!(window.find_all("ParserMediaDownload").len(), 4);
        // 历史卡片与操作按钮存在。
        assert!(window.try_find("AssetParserInlineHistoryCard").is_some());
        assert!(window.try_find("AssetParserInlineHistoryList").is_some());
        assert!(window.try_find("ParserInlineHistoryReparse").is_some());
        assert!(window.try_find("ParserInlineHistoryRedownload").is_some());
        assert!(window.try_find("ParserInlineHistoryDelete").is_some());
    });

    // 类型筛选：全部/图片/视频/音频。
    for (id, filter, expected_types) in [
        (
            "ParserFilterImages",
            ParserFilter::Images,
            vec!["图片", "图片"],
        ),
        ("ParserFilterVideos", ParserFilter::Videos, vec!["视频"]),
        ("ParserFilterAudio", ParserFilter::Audio, vec!["音频"]),
        (
            "ParserFilterAll",
            ParserFilter::All,
            vec!["视频", "图片", "图片", "音频"],
        ),
    ] {
        let _ = cx.update_window(handle, |_, window, cx| {
            window.render_frame(cx);
            window.click(id, cx);
            window.render_frame(cx);
        });
        cx.update(|cx| {
            let page_ref = page.read(cx);
            assert_eq!(page_ref.active_filter, filter);
            let visible = page_ref.visible_groups();
            let types: Vec<&str> = visible.iter().map(|g| g.media_type.as_str()).collect();
            assert_eq!(types, expected_types, "筛选 {id} 结果不符");
        });
    }

    // 快捷选择：仅视频、仅图片、全选、清空。
    let _ = cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        window.click("ParserSelectVideos", cx);
        window.render_frame(cx);
        assert_eq!(page.read(cx).selected_count(), 1);
        assert!(page.read(cx).selected_group_keys.contains("video-group"));

        window.click("ParserSelectImages", cx);
        window.render_frame(cx);
        assert_eq!(page.read(cx).selected_count(), 2);
        assert!(page.read(cx).selected_group_keys.contains("image-a"));
        assert!(page.read(cx).selected_group_keys.contains("image-b"));
        assert!(!page.read(cx).selected_group_keys.contains("video-group"));

        window.click("ParserSelectAll", cx);
        window.render_frame(cx);
        assert_eq!(page.read(cx).selected_count(), 4);

        window.click("ParserClearSelection", cx);
        window.render_frame(cx);
        assert_eq!(page.read(cx).selected_count(), 0);
    });

    // 清晰度循环切换。
    let _ = cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        window.click("ParserMediaQuality", cx);
        window.render_frame(cx);
        let page_ref = page.read(cx);
        let group = page_ref
            .build_groups()
            .into_iter()
            .find(|g| g.key == "video-group")
            .expect("视频分组存在");
        assert_eq!(page_ref.variant_index(&group), 1);
        let key = media_download_key(group.variants.first().unwrap());
        assert!(!page_ref.downloads.contains_key(&key));
    });

    // 历史删除并持久化清空。
    cx.update(|cx| {
        let stored = cx.global::<AppState>().parser.load_local_store();
        assert_eq!(stored.history.len(), 1);
        assert_eq!(stored.history[0].id, "history-1");
    });
    let _ = cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        window.click("ParserInlineHistoryDelete", cx);
        window.render_frame(cx);
        assert!(page.read(cx).history.is_empty());
        assert!(window.try_find("AssetParserInlineHistoryList").is_none());
    });
    cx.update(|cx| {
        let stored = cx.global::<AppState>().parser.load_local_store();
        assert!(stored.history.is_empty());
    });
}

#[gpui_kit::test]
async fn asset_parser_account_modal_login_save_clear_and_home(cx: &mut TestAppContext) {
    let root = fresh_dir("account");
    let backend = Arc::new(FakeBackend::new());
    backend.on(names::PARSER_API_ENVELOPE, |_| {
        Ok(json!({
            "success": true,
            "invalidSession": false,
            "message": "",
            "dataJson": "{\"session_id\":\"sid-test\"}"
        }))
    });
    let mut platform = PlatformBundle::fake(root.clone());
    let http = Arc::new(FakeHttpClient::default());
    http.insert(
        "https://parse.flyinglife.cn/api/login.php",
        200,
        br#"{"success":true}"#.to_vec(),
    );
    platform.http = http;
    let shell = Arc::new(FakeShellOps::default());
    platform.shell = shell.clone();
    cx.update(|cx| init_app(backend, platform, cx));
    let (page, handle) = open_page(cx).await;

    // 从页面入口打开账号弹窗。
    let _ = cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        window.click("AssetParserManageAccount", cx);
        window.render_frame(cx);
        assert!(page.read(cx).account_modal.read(cx).open);
        assert!(window.try_find("ParserAccountDialog").is_some());
        assert!(window.try_find("ParserAccountEmail").is_some());
        assert!(window.try_find("ParserAccountPassword").is_some());
        assert!(window.try_find("ParserAccountOpenHomePageButton").is_some());
    });

    // 密码掩码切换。
    let _ = cx.update_window(handle, |_, window, cx| {
        let modal = page.read(cx).account_modal.clone();
        assert!(modal.read(cx).masked);
        window.click("ParserAccountPasswordToggle", cx);
        assert!(!modal.read(cx).masked);
        window.render_frame(cx);
        window.click("ParserAccountPasswordToggle", cx);
        assert!(modal.read(cx).masked);
    });

    // 仅保存：校验空输入。
    let _ = cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        window.click("ParserAccountSaveOnly", cx);
        window.render_frame(cx);
        let modal = page.read(cx).account_modal.clone();
        assert!(modal.read(cx).status_is_error);
        assert!(modal.read(cx).saved_email.is_none());
    });

    // 填写邮箱与密码并仅保存到本机 DPAPI。
    let _ = cx.update_window(handle, |_, window, cx| {
        let modal = page.read(cx).account_modal.clone();
        modal.update(cx, |modal, cx| {
            modal.email_input.update(cx, |input, cx| {
                input.set_value("user@example.com", window, cx);
            });
            modal.password_input.update(cx, |input, cx| {
                input.set_value("secret123", window, cx);
            });
        });
        window.render_frame(cx);
        window.click("ParserAccountSaveOnly", cx);
        window.render_frame(cx);
        assert_eq!(
            modal.read(cx).saved_email.as_deref(),
            Some("user@example.com")
        );
        assert!(!modal.read(cx).status_is_error);
    });
    let auth_file = cx.update(|cx| {
        let state = cx.global::<AppState>();
        let file = state.platform.paths.parser_auth_candidates()[0].clone();
        let creds = state.parser.load_credentials().expect("凭据已保存");
        assert_eq!(creds.email, "user@example.com");
        assert_eq!(creds.password, "secret123");
        assert!(creds.session_id.is_empty());
        assert!(file.is_file());
        file
    });
    // 保存后列表页账号提示条消失（选择 flyparse 验证）。
    let _ = cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        window.click("ParserAccountCancel", cx);
        window.render_frame(cx);
        assert!(!page.read(cx).account_modal.read(cx).open);
        window.click("ParserSourceFlyparse", cx);
        window.render_frame(cx);
        assert!(window.try_find("AssetParserAccountBar").is_none());
        window.click("AssetParserManageAccount", cx);
        window.render_frame(cx);
    });

    // 保存并登录：后台调用 flyparse_login，成功后写入 session_id。
    let _ = cx.update_window(handle, |_, window, cx| {
        let modal = page.read(cx).account_modal.clone();
        modal.update(cx, |modal, cx| {
            modal.email_input.update(cx, |input, cx| {
                input.set_value("login@example.com", window, cx);
            });
            modal.password_input.update(cx, |input, cx| {
                input.set_value("pw456", window, cx);
            });
        });
        window.render_frame(cx);
        window.click("ParserAccountLogin", cx);
    });
    for _ in 0..20 {
        cx.run_until_parked();
        let done = cx.update(|cx| !page.read(cx).account_modal.read(cx).is_logging_in);
        if done {
            break;
        }
    }
    cx.update(|cx| {
        let state = cx.global::<AppState>();
        let modal = page.read(cx).account_modal.read(cx);
        assert!(!modal.is_logging_in, "登录应在后台完成后复位");
        assert!(!modal.status_is_error, "登录状态：{}", modal.status);
        assert_eq!(modal.saved_email.as_deref(), Some("login@example.com"));
        let creds = state.parser.load_credentials().expect("登录后凭据");
        assert_eq!(creds.email, "login@example.com");
        assert_eq!(creds.session_id, "sid-test");
    });

    // 打开网站主页：使用注入的 ShellOps，不拉起真实浏览器。
    let _ = cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        window.click("ParserAccountOpenHomePageButton", cx);
        window.render_frame(cx);
        let modal = page.read(cx).account_modal.clone();
        assert!(
            modal
                .read(cx)
                .status
                .contains("https://parse.flyinglife.cn/")
        );
    });
    assert_eq!(
        *shell.opened_urls.lock().unwrap(),
        vec!["https://parse.flyinglife.cn/".to_string()]
    );

    // 清除已保存凭据：文件移除、输入清空、当前登录态清空。
    let _ = cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        window.click("ParserAccountClearCredentials", cx);
        window.render_frame(cx);
        let modal = page.read(cx).account_modal.clone();
        assert!(modal.read(cx).saved_email.is_none());
        assert!(!modal.read(cx).status_is_error);
        assert!(modal.read(cx).email_value(cx).is_empty());
        assert!(modal.read(cx).password_value(cx).is_empty());
    });
    cx.run_until_parked();
    let _ = cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        assert!(!page.read(cx).has_saved_account);
    });
    assert!(!auth_file.exists());
    cx.update(|cx| {
        assert!(cx.global::<AppState>().parser.load_credentials().is_none());
    });
}

#[gpui_kit::test]
async fn asset_parser_loads_winui_history_reparse_and_cached_cover(cx: &mut TestAppContext) {
    let root = fresh_dir("winui-history");
    let parser_dir = root.join("Roaming").join("MediaTools").join("asset-parser");
    let thumbs_dir = parser_dir.join("thumbnails");
    std::fs::create_dir_all(&thumbs_dir).unwrap();
    let img = image::RgbaImage::from_pixel(64, 64, image::Rgba([64, 128, 220, 255]));
    img.save(thumbs_dir.join("cover.png")).unwrap();
    let history = json!({
        "Options": {},
        "History": [{
            "Id": "winui-1",
            "CreatedAt": "2026-12-31T12:00:00+08:00",
            "OriginalLink": "https://v.douyin.com/winui-original/",
            "Source": "parse-video",
            "Title": "WinUI 历史作品",
            "Text": "文案",
            "Status": "解析完成",
            "Summary": "完成",
            "ThumbnailUrl": "https://cdn.example.com/cover-source.jpg",
            "ThumbnailCacheFile": "cover.png",
            "UsedImageFallback": false,
            "MediaItems": [{
                "Id": "m1",
                "GroupKey": "g1",
                "Name": "1080P 视频",
                "Url": "https://cdn.example.com/v.mp4",
                "ThumbnailUrl": "https://cdn.example.com/thumb.jpg",
                "Type": "视频",
                "Quality": "1080p",
                "Bitrate": "",
                "Format": "mp4",
                "Size": ""
            }]
        }]
    });
    std::fs::write(
        parser_dir.join("history.json"),
        serde_json::to_string_pretty(&history).unwrap(),
    )
    .unwrap();

    let backend = Arc::new(FakeBackend::new());
    let platform = PlatformBundle::fake(root.clone());
    cx.update(|cx| init_app(backend, platform, cx));
    let (page, handle) = open_page(cx).await;
    cx.run_until_parked();
    cx.run_until_parked();

    let _ = cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        {
            let page_ref = page.read(cx);
            let entry = page_ref.history.first().expect("WinUI 历史应载入");
            assert_eq!(entry.original_link, "https://v.douyin.com/winui-original/");
            assert_eq!(entry.media_items.len(), 1);
            assert_eq!(entry.thumbnail_cache_file, "cover.png");
            assert_eq!(
                page_ref
                    .history_cover_urls
                    .get("winui-1")
                    .map(String::as_str),
                Some("https://cdn.example.com/cover-source.jpg")
            );
            assert!(
                page_ref.thumbnails.contains_key("history|winui-1"),
                "应读取 ThumbnailCacheFile 缓存封面"
            );
        }
        window.click("ParserInlineHistoryReparse", cx);
        let value = page.read(cx).links_input.read(cx).value().to_string();
        assert_eq!(value, "https://v.douyin.com/winui-original/");
        let title = page.read(cx).error_banner.as_ref().map(|b| b.1.clone());
        assert_ne!(title.as_deref(), Some("请先粘贴链接"));
    });
    cx.run_until_parked();
    cx.run_until_parked();
    let _ = cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
    });
}

#[gpui_kit::test]
async fn asset_parser_history_without_link_prompts_clearly(cx: &mut TestAppContext) {
    let root = fresh_dir("no-link");
    let backend = Arc::new(FakeBackend::new());
    let platform = PlatformBundle::fake(root.clone());
    cx.update(|cx| init_app(backend, platform, cx));
    let (page, handle) = open_page(cx).await;

    let entry = ParserHistoryEntry {
        id: "no-link-1".to_string(),
        created_at: "2026-12-31_12-00-00".to_string(),
        original_link: String::new(),
        source: "parse-video".to_string(),
        title: "无链接历史记录".to_string(),
        summary: "旧记录".to_string(),
        status: "解析完成".to_string(),
        media_items: Vec::new(),
        ..Default::default()
    };
    cx.update(|cx| {
        page.update(cx, |page, cx| {
            page.push_history_entry(entry.clone(), cx);
        });
    });
    let _ = cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        let input = page.read(cx).links_input.clone();
        input.update(cx, |state, cx| {
            state.set_value("keep-me", window, cx);
        });
        window.click("ParserInlineHistoryReparse", cx);
        window.render_frame(cx);
        let page_ref = page.read(cx);
        let banner = page_ref.error_banner.as_ref().expect("无链接应提示错误条");
        assert!(banner.2.contains("该记录无原始链接"), "提示：{}", banner.2);
        assert!(!banner.2.contains("请先粘贴链接"));
        assert_eq!(
            input.read(cx).value().as_ref(),
            "keep-me",
            "不得清空输入或落入粘贴链接流程"
        );
        assert!(!page_ref.is_parsing);
    });
    let _ = cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
        window.click("ParserInlineHistoryRedownload", cx);
        window.render_frame(cx);
        let page_ref = page.read(cx);
        let banner = page_ref.error_banner.as_ref().expect("无链接下载应提示");
        assert!(banner.2.contains("该记录无原始链接"), "提示：{}", banner.2);
    });
    let _ = cx.update_window(handle, |_, window, cx| {
        window.render_frame(cx);
    });
}
