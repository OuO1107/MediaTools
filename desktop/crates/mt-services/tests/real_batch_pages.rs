//! 运行前将 MEDIATOOLS_TEST_ROOT 指向专用临时目录，DLL 也用它约束时间线读写。
//! cargo test -p mt-services --test real_batch_pages -- --ignored --nocapture

use mt_backend::{CancelToken, NativeBackend};
use mt_contract::watermark::{
    WatermarkOptionsState, WatermarkPresetState, WatermarkQueueItemState,
};
use mt_platform::PlatformBundle;
use mt_services::{TimelineService, WatermarkService};
use serde_json::Value;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

const LIBRARY: &str = "D:/muse/perf-test-lib";

fn backend() -> Arc<NativeBackend> {
    let dll = std::env::var("MT_BACKEND_DLL")
        .unwrap_or_else(|_| "D:/muse/MediaTools-gpui-skeleton/backend/rust_lut_backend.dll".into());
    Arc::new(NativeBackend::load_verified(Path::new(&dll)).expect("加载 ABI 2 后端"))
}

fn test_root() -> PathBuf {
    let root = PathBuf::from(std::env::var_os("MEDIATOOLS_TEST_ROOT").expect("请指定临时测试目录"));
    assert!(root.is_absolute() && root.parent().is_some() && root.is_dir());
    root
}

#[cfg(windows)]
#[test]
#[ignore = "需真实 DLL、Windows DPAPI 与独立测试目录"]
fn real_parser_dpapi_roundtrip() {
    use mt_services::{AssetParserService, ParserAuthCredentials};
    let root = test_root().join(format!("parser-{}", uuid::Uuid::new_v4()));
    let mut platform = PlatformBundle::fake(root.clone());
    platform.dpapi = Arc::new(mt_platform::Win32DpapiStore);
    let file = platform.paths.parser_auth_candidates()[0].clone();
    assert!(file.starts_with(&root));
    let parser = AssetParserService::new(backend(), platform.clone());
    let test_input = ParserAuthCredentials {
        email: "phase3@example.invalid".into(),
        password: uuid::Uuid::new_v4().to_string(),
        session_id: String::new(),
    };
    parser.save_credentials(&test_input).expect("隔离保存");
    let bytes = fs::read(&file).expect("读取测试密文");
    assert!(
        !bytes
            .windows(test_input.password.len())
            .any(|window| window == test_input.password.as_bytes())
    );
    let reader = AssetParserService::new(backend(), platform);
    let roundtrip = reader.load_credentials().expect("重建服务后回读");
    assert!(roundtrip.password == test_input.password && roundtrip.email == test_input.email);
    fs::remove_dir_all(root).expect("清理独立测试目录");
}

#[test]
#[ignore = "需真实 DLL、隔离目录及测试库的透明 PNG 与照片"]
fn real_watermark_two_slots_export_png() {
    let backend = backend();
    let root = test_root().join(format!("watermark-{}", uuid::Uuid::new_v4()));
    let inputs = root.join("images");
    let out = root.join("out");
    fs::create_dir_all(&inputs).expect("创建隔离输入目录");
    let svc = WatermarkService::new(backend, PlatformBundle::fake(root.clone()));
    let wide = inputs.join("wide.png");
    fs::copy(
        Path::new(LIBRARY).join("SorterInput/images/design/renders_png/shot_1080p_0002_0842.png"),
        &wide,
    )
    .expect("复制测试照片");
    let original = image::open(&wide).expect("读取横图副本");
    original
        .rotate90()
        .save(inputs.join("tall.png"))
        .expect("旋转副本生成竖图");
    assert!(
        svc.select_watermark_png(&Default::default(), &wide.to_string_lossy())
            .is_err(),
        "不透明底图应被拒绝"
    );

    let select = |name: &str| {
        let source = Path::new(LIBRARY)
            .join("_perf/rust-ctrl-20261230")
            .join(name);
        let copy = root.join(source.file_name().expect("水印名"));
        fs::copy(&source, &copy).expect("复制透明 PNG");
        svc.select_watermark_png(&Default::default(), &copy.to_string_lossy())
            .expect("校验水印")
    };
    let draft = WatermarkPresetState {
        overlay_mode: 1,
        landscape_slot: select("image/baseline/fixtures/stamp.png"),
        portrait_slot: select("fix-136-jpeg/orientation/mark.png"),
        ..Default::default()
    };
    let preset = svc.save_preset(&draft, "横竖双槽").expect("保存双槽");
    for portrait in [false, true] {
        assert!(svc.is_slot_ready(&preset, portrait));
        let cache = svc.slot_file_path(&preset, portrait);
        assert!(Path::new(&cache).starts_with(svc.base_root()));
        assert_eq!(
            fs::read(cache).expect("读缓存"),
            fs::read(svc.slot_file_path(&draft, portrait)).expect("读水印副本")
        );
    }
    let options = WatermarkOptionsState {
        active_preset_id: preset.id.clone(),
        presets: vec![preset.clone()],
        use_custom_output_directory: true,
        custom_output_directory: out.to_string_lossy().into_owned(),
        output_format: 2,
        open_output_after_export: false,
        ..Default::default()
    };
    let images = svc
        .expand_and_probe_images(&[inputs.to_string_lossy().into_owned()])
        .expect("导入照片");
    let queue: Vec<_> = images
        .into_iter()
        .map(|img| WatermarkQueueItemState {
            source_path: img.source_path,
            source_root: img.source_root,
            display_width: img.width,
            display_height: img.height,
            ..Default::default()
        })
        .collect();
    assert_eq!(queue.len(), 2);
    let result = svc
        .run_export_batch(&queue, &options, CancelToken::new())
        .expect("导出 PNG");
    assert_eq!(
        (
            result.succeeded,
            result.failed,
            result.skipped,
            result.cancelled
        ),
        (2, 0, 0, false),
        "{result:?}"
    );
    for item in &queue {
        let (_, path) = result
            .outputs
            .iter()
            .find(|(src, _)| src == &item.source_path)
            .expect("缺少成品");
        assert_eq!(path, &svc.resolve_destination(item, &options));
        assert!(Path::new(path).starts_with(&out));
        let source = image::open(&item.source_path).expect("原图").into_rgb8();
        let bytes = fs::read(path).expect("成品");
        assert_eq!(
            image::guess_format(&bytes).expect("格式"),
            image::ImageFormat::Png
        );
        let output = image::load_from_memory(&bytes)
            .expect("解码成品")
            .into_rgb8();
        assert_eq!(source.dimensions(), output.dimensions());
        assert_eq!(output.get_pixel(0, 0), source.get_pixel(0, 0));
        let rect = svc.calculate_rect(item, &preset);
        let x = (rect.x + rect.width / 2) as u32;
        let y = (rect.y + rect.height / 2) as u32;
        let pixel = output.get_pixel(x, y);
        assert_ne!(pixel, source.get_pixel(x, y));
        // 横版章中心偏青，竖版章为半透明洋红，反选槽位时两个断言都会失败。
        if source.width() > source.height() {
            assert!(pixel[1] > pixel[0], "横图中心 {pixel:?}");
        } else {
            assert!(pixel[0] > pixel[1], "竖图中心 {pixel:?}");
        }
        eprintln!(
            "{path} {:?} {} bytes, center={pixel:?}",
            output.dimensions(),
            bytes.len()
        );
    }
    assert_eq!(fs::read_dir(out).expect("导出目录").count(), 2);
    // 模拟队列中一张照片在探测后丢失，另一张仍须发布。
    let mut mixed = queue;
    mixed[0].source_path = inputs.join("missing.png").to_string_lossy().into_owned();
    let partial = svc
        .run_export_batch(&mixed, &options, CancelToken::new())
        .expect("部分失败批次");
    assert_eq!((partial.succeeded, partial.failed), (1, 1), "{partial:?}");
    assert_eq!(partial.failures[0].0, mixed[0].source_path);
    assert_eq!(partial.outputs[0].0, mixed[1].source_path);
    assert!(Path::new(&partial.outputs[0].1).is_file());
    fs::remove_dir_all(root).expect("清理水印测试目录");
}

#[test]
#[ignore = "需真实 DLL、隔离目录及测试库的明文 normal 工程与 ffprobe"]
fn real_timeline_discover_parse_and_convert_plain_draft() {
    let backend = backend();
    let root = test_root();
    let tag = format!("plain-{}", uuid::Uuid::new_v4());
    let work = root.join(&tag);
    let out = root.join("TimelineOutput").join(&tag);
    let project = work.join("normal");
    let media = work.join("Media");
    fs::create_dir_all(&project).expect("创建隔离工程");
    fs::create_dir(&media).expect("创建隔离媒体目录");
    let library = Path::new(LIBRARY).join("_perf/rust-svc-20261230/resolve-ab/root");
    let path = project.join("draft_content.json");
    fs::copy(library.join("Drafts/good/normal/draft_content.json"), &path).expect("复制明文草稿");
    let mut doc: Value =
        serde_json::from_slice(&fs::read(&path).expect("草稿副本")).expect("明文 JSON");
    for key in ["videos", "audios"] {
        for clip in doc["materials"][key].as_array_mut().expect("素材列表") {
            let name = Path::new(clip["path"].as_str().expect("素材路径"))
                .file_name()
                .expect("素材名");
            let dest = media.join(name);
            fs::copy(library.join("Media").join(name), &dest).expect("复制音视频");
            clip["path"] = Value::String(dest.to_string_lossy().into_owned());
        }
    }
    fs::write(&path, serde_json::to_vec(&doc).expect("序列化副本")).expect("更新隔离引用");
    let svc = TimelineService::new(backend, PlatformBundle::fake(root));
    let projects = svc.discover_projects(&[work.to_string_lossy().into_owned()], true);
    assert_eq!(projects.len(), 1);
    let draft = &projects[0].drafts[0].json_path;
    assert_eq!(Path::new(draft), path);
    let (timeline, decrypted) = svc
        .load_and_parse_draft(draft, &CancelToken::new())
        .expect("解析明文草稿");
    assert!(!decrypted && timeline.has_exportable_segment && timeline.error.is_empty());
    assert_eq!(timeline.resolution, "1920×1080");
    assert_eq!(timeline.fps, 30.0);
    assert_eq!(timeline.duration_microseconds, 15_000_000);
    assert_eq!(timeline.clips.len(), 105);
    let ffprobe = work.join("ffprobe.exe");
    fs::copy(Path::new(LIBRARY).join("Tools/ffprobe.exe"), &ffprobe).expect("复制 ffprobe");
    let progress = Mutex::new(Vec::new());
    let result = svc
        .run_conversion(
            draft,
            &out.to_string_lossy(),
            "audio_df,audio_comp,video_df",
            &ffprobe.to_string_lossy(),
            None,
            CancelToken::new(),
            &|pct, _| {
                if pct >= 0 {
                    progress.lock().expect("进度锁").push(pct);
                }
            },
        )
        .expect("转换明文草稿");
    let progress = progress.into_inner().expect("进度");
    assert_eq!(progress.last(), Some(&100));
    assert!(result.completion_delivered);
    let version = Path::new(&result.output_directory);
    assert!(version.starts_with(&out));
    assert!(Path::new(&result.summary_path).starts_with(version));
    let summary: Value = serde_json::from_slice(&fs::read(&result.summary_path).expect("读取摘要"))
        .expect("摘要 JSON");
    eprintln!(
        "{} clips, {} us, progress={progress:?}",
        timeline.clips.len(),
        timeline.duration_microseconds
    );
    for key in ["final_xml", "backup_xml", "pure_video_xml"] {
        let xml_path = Path::new(summary[key].as_str().expect("XML 路径"));
        assert!(xml_path.starts_with(version));
        let xml = fs::read_to_string(xml_path).expect("读取成品 XML");
        assert!(xml.contains("<xmeml") && xml.contains("</xmeml>"));
        assert!(xml.contains(&tag) && xml.contains("clip_0.mp4"));
        assert_eq!(xml.contains("tone_0.m4a"), key != "pure_video_xml");
        let clips = xml.matches("<clipitem ").count();
        if key == "pure_video_xml" {
            assert_eq!(clips, 60);
        } else {
            assert!(clips >= 100);
        }
        eprintln!("{} {clips} clips, {} bytes", xml_path.display(), xml.len());
    }
    fs::remove_dir_all(work).expect("清理明文副本");
    fs::remove_dir_all(out).expect("清理转换结果");
}
