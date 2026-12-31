//! 阶段 2 服务层真实 DLL 端到端集成测试（默认 `#[ignore]`，设置 `MT_BACKEND_DLL` 后运行）。
//! 测试素材严格限定于 `D:\muse\perf-test-lib`，不触碰用户个人原片或真实 AppData。

use mt_backend::{CancelToken, NativeBackend};
use mt_contract::format::FormatMediaCategory;
use mt_contract::photo_layout::{LayoutExportSettings, LayoutMode, LayoutModeState};
use mt_platform::PlatformBundle;
use mt_services::{
    ExportOutcome, FormatConvertService, LutPreviewParams, LutSplitService, PhotoLayoutService,
    QueueRunEvent, QueueRunItemInput, SettingsService, split_by_orientation,
};
use serde_json::json;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex, OnceLock};

fn load_real_backend() -> Arc<NativeBackend> {
    // 与桌面宿主一致，整个测试进程共用一个 ABI 2 实例，避免在后台线程存活时卸载 DLL。
    static BACKEND: OnceLock<Arc<NativeBackend>> = OnceLock::new();
    BACKEND
        .get_or_init(|| {
            let dll = std::env::var("MT_BACKEND_DLL").unwrap_or_else(|_| {
                "D:/muse/MediaTools-gpui-skeleton/backend/rust_lut_backend.dll".into()
            });
            Arc::new(
                NativeBackend::load_verified(Path::new(&dll))
                    .expect("加载真实 rust_lut_backend.dll 失败"),
            )
        })
        .clone()
}

fn fresh_temp_dir(tag: &str) -> PathBuf {
    let dir = std::env::temp_dir().join(format!("mt-services-{tag}-{}", uuid::Uuid::new_v4()));
    let _ = std::fs::create_dir_all(&dir);
    dir
}

#[test]
#[ignore = "需真实 rust_lut_backend.dll 与测试素材库，运行：cargo test -p mt-services --test real_services -- --ignored"]
fn real_settings_service_preserves_unknown_fields_and_roundtrips_backup() {
    let backend = load_real_backend();
    let root = fresh_temp_dir("settings");
    let platform = PlatformBundle::fake(root.clone());
    let settings_path = platform.paths.settings_file.clone();
    std::fs::create_dir_all(settings_path.parent().expect("parent")).expect("mkdir");
    let seed = r#"{"Version":1,"ThemeMode":"Dark","FutureUnknownKey":{"keep":42},"ToolInstallations":{"ffprobe":{"Extra":[1,2,3]}}}"#;
    std::fs::write(&settings_path, seed).expect("seed settings");

    let svc = SettingsService::new(backend, platform);
    let mut loaded = svc.load_on_startup();
    assert_eq!(loaded.theme_mode(), "Dark");
    assert_eq!(loaded.raw()["FutureUnknownKey"]["keep"], json!(42));
    assert!(
        svc.first_launch_backup_path().is_some(),
        "首次启动必须自动备份旧设置"
    );

    let backup = svc.first_launch_backup_path().expect("备份路径");
    let mut other_page = svc.snapshot();
    let mut same_field = svc.snapshot();
    loaded.set_theme_mode("Light");
    let updated = svc.commit(loaded).expect("commit");
    assert_eq!(updated.theme_mode(), "Light");
    assert_eq!(
        updated.raw()["FutureUnknownKey"]["keep"],
        json!(42),
        "写入设置不得丢弃未知字段"
    );
    other_page.set_tool_path("ffprobe", "test.exe", "test");
    let merged = svc.commit(other_page).expect("合并不同页面的修改");
    assert_eq!(merged.theme_mode(), "Light");
    same_field.set_theme_mode("System");
    assert!(
        svc.commit(same_field)
            .expect_err("同字段冲突应阻止覆盖")
            .contains("ThemeMode")
    );
    let persisted: serde_json::Value =
        serde_json::from_slice(&std::fs::read(&settings_path).expect("读回设置"))
            .expect("解析设置");
    assert_eq!(persisted["ThemeMode"], "Light");
    assert_eq!(persisted["FutureUnknownKey"]["keep"], 42);
    assert_eq!(
        persisted["ToolInstallations"]["ffprobe"]["Extra"],
        json!([1, 2, 3])
    );
    assert_eq!(
        persisted["ToolInstallations"]["ffprobe"]["Path"],
        "test.exe"
    );
    svc.load_on_startup();
    assert_eq!(svc.first_launch_backup_path().as_ref(), Some(&backup));
    assert_eq!(std::fs::read_to_string(backup).expect("读回首次备份"), seed);

    let tpl = svc
        .validate_ingest_template(r"D:\MediaIngest", "{年份}年/{月份}月/{日期}_{项目}")
        .expect("validate_ingest_template");
    assert!(!tpl.is_empty());
    let folder = svc
        .validate_folder_name("横屏视频")
        .expect("validate_folder_name");
    assert_eq!(folder, "横屏视频");

    let backup_file = root.join("exported-backup.json");
    let exp = svc
        .export_backup(&backup_file, "1.0.140-gpui-test")
        .expect("export_backup");
    assert!(Path::new(&exp.output_path).is_file());

    let _ = std::fs::remove_dir_all(&root);
}

#[test]
#[ignore = "需真实 rust_lut_backend.dll 与 D:\\muse\\perf-test-lib 素材"]
fn real_format_convert_service_converts_wav_and_persists_history() {
    let wav = Path::new(r"D:\muse\perf-test-lib\_perf\rust-svc-20261230\input\wave-test.wav");
    let ffmpeg = Path::new(r"D:\muse\perf-test-lib\Tools\ffmpeg.exe");
    let ffprobe = Path::new(r"D:\muse\perf-test-lib\Tools\ffprobe.exe");
    assert!(wav.is_file(), "缺少测试音频 {}", wav.display());
    assert!(ffmpeg.is_file(), "缺少测试 ffmpeg {}", ffmpeg.display());

    let backend = load_real_backend();
    let root = fresh_temp_dir("fmt");
    let out_dir = root.join("out");
    std::fs::create_dir_all(&out_dir).expect("mkdir out");

    let svc = FormatConvertService::new(backend);
    let targets = svc.targets_for_category(FormatMediaCategory::Audio);
    let flac = targets
        .into_iter()
        .find(|t| t.extension.eq_ignore_ascii_case(".flac"))
        .expect("音频目标应包含 .flac");

    let stream_info = svc.probe_stream(
        wav.to_string_lossy().as_ref(),
        ffprobe.to_string_lossy().as_ref(),
        CancelToken::new(),
    );

    let events = Arc::new(Mutex::new(Vec::<String>::new()));
    let ev_sink = events.clone();
    let history_items = Arc::new(Mutex::new(Vec::new()));
    let hist_sink = history_items.clone();

    let summary = svc.run_batch(
        vec![QueueRunItemInput {
            item_id: "wav-1".into(),
            source_path: wav.to_string_lossy().into_owned(),
            file_name: "wave-test.wav".into(),
            category: FormatMediaCategory::Audio,
            source_badge: "WAV".into(),
            target: flac,
            stream_info,
            cancel: CancelToken::new(),
        }],
        Some(out_dir.to_string_lossy().as_ref()),
        ffmpeg.to_string_lossy().as_ref(),
        ffprobe.to_string_lossy().as_ref(),
        None,
        CancelToken::new(),
        &move |ev| match ev {
            QueueRunEvent::ItemStarted { item_id } => {
                if let Ok(mut g) = ev_sink.lock() {
                    g.push(format!("start:{item_id}"));
                }
            }
            QueueRunEvent::ItemProgress { .. } => {}
            QueueRunEvent::ItemFinished {
                item_id,
                history_entry,
                ..
            } => {
                if let Ok(mut g) = ev_sink.lock() {
                    g.push(format!("finish:{item_id}"));
                }
                if let Some(entry) = history_entry
                    && let Ok(mut h) = hist_sink.lock()
                {
                    h.push(*entry);
                }
            }
        },
    );

    assert_eq!(summary.succeeded, 1, "真实 WAV -> FLAC 应成功");
    assert_eq!(summary.failed, 0);
    assert_eq!(summary.output_paths.len(), 1);
    assert!(Path::new(&summary.output_paths[0]).is_file());

    let hist_entries = history_items.lock().expect("lock").clone();
    assert_eq!(hist_entries.len(), 1);
    let hist_file = root.join("history.json").to_string_lossy().into_owned();
    let candidates = vec![hist_file.clone()];
    let saved = svc
        .save_history(&candidates, &hist_entries)
        .expect("save_history");
    assert_eq!(saved.as_deref(), Some(hist_file.as_str()));
    let reloaded = svc.load_history(&candidates);
    assert_eq!(reloaded.len(), 1);
    assert_eq!(reloaded[0].category, FormatMediaCategory::Audio);

    let _ = std::fs::remove_dir_all(&root);
}

#[test]
#[ignore = "需真实 rust_lut_backend.dll 与 D:\\muse\\perf-test-lib\\SorterInput\\images\\photos"]
fn real_photo_layout_service_probes_computes_and_exports() {
    let photos_dir = Path::new(r"D:\muse\perf-test-lib\SorterInput\images\design\renders");
    assert!(photos_dir.is_dir(), "缺少测试图库 {}", photos_dir.display());
    let mut sample_paths: Vec<String> = std::fs::read_dir(photos_dir)
        .expect("read_dir")
        .flatten()
        .map(|e| e.path())
        .filter(|p| p.is_file())
        .take(3)
        .map(|p| p.to_string_lossy().into_owned())
        .collect();
    sample_paths.sort();
    assert!(sample_paths.len() >= 2, "测试照片不足 2 张");

    let backend = load_real_backend();
    let root = fresh_temp_dir("layout");
    let out_dir = root.join("export");
    std::fs::create_dir_all(&out_dir).expect("mkdir export");

    let svc = PhotoLayoutService::new(backend);
    let probed = svc
        .import_and_probe(&sample_paths, &[])
        .expect("import_and_probe");
    assert_eq!(probed.len(), sample_paths.len());

    // 验证真实 JPG 解码为预乘 BGRA 预览位图有效且非空
    let preview = PhotoLayoutService::decode_preview_bgra(&sample_paths[0], sample_paths.len())
        .expect("decode_preview_bgra 应成功解码真实 JPG");
    assert!(preview.width > 0 && preview.width <= 1600);
    assert!(preview.height > 0 && preview.height <= 1600);
    assert_eq!(
        preview.bgra.len(),
        (preview.width * preview.height * 4) as usize
    );
    assert!(
        preview.bgra.iter().any(|&b| b != 0 && b != 255),
        "解码预览位图应包含有效彩色像素"
    );

    let (mut landscape, mut portrait) = split_by_orientation(probed);
    let layout = LayoutModeState {
        mode: LayoutMode::Grid.as_i32(),
        gap: 12,
        rows: 0,
        columns: 2,
        portrait: false,
    };
    if !landscape.is_empty() {
        let bounds = svc.compute_layout(&mut landscape, &layout, 1200);
        assert!(bounds.width > 0.0 && bounds.height > 0.0);
    }
    if !portrait.is_empty() {
        let bounds = svc.compute_layout(&mut portrait, &layout, 1200);
        assert!(bounds.width > 0.0 && bounds.height > 0.0);
    }

    let settings = LayoutExportSettings {
        output_directory: out_dir.to_string_lossy().into_owned(),
        output_width: 1200,
        format: 0, // JPEG
        maximum_file_size_megabytes: 5.0,
        ppi: 300,
        ..Default::default()
    };

    let outcome = svc.export_all(
        &landscape,
        &portrait,
        &layout,
        &settings,
        None,
        CancelToken::new(),
    );
    match outcome {
        ExportOutcome::Done {
            generated,
            total_bytes,
        } => {
            assert!(!generated.is_empty());
            assert!(total_bytes > 1024);
            for path in &generated {
                assert!(Path::new(path).is_file(), "导出文件不存在：{path}");
            }
        }
        other => panic!("期望导出成功，实际：{other:?}"),
    }

    let _ = std::fs::remove_dir_all(&root);
}

#[test]
#[ignore = "需真实 rust_lut_backend.dll、RTX GPU 与 D:\\muse\\perf-test-lib\\_perf\\warm-grade.cube"]
fn real_lut_service_gpu_matches_cpu_and_computes_delta_scope() {
    let cube = Path::new(r"D:\muse\perf-test-lib\_perf\warm-grade.cube");
    assert!(cube.is_file(), "缺少测试 LUT {}", cube.display());

    let backend = load_real_backend();
    let svc = LutSplitService::new(backend);

    let loaded = svc
        .load_cube(cube.to_string_lossy().as_ref())
        .expect("加载测试 .cube 失败");
    assert!(loaded.size >= 17, "LUT 边长应 >= 17");
    let mapped = svc
        .map_lut(&loaded, &LutPreviewParams::default())
        .expect("映射 3D LUT 失败");

    // 构造 64×64 彩色测试帧，验证 GPU(D3D11) 主路与 CPU 对照路径像素一致性（最大单通道误差 <= 1 LSB）
    let (w, h) = (64u32, 64u32);
    let mut src_rgba = vec![0u8; (w * h * 4) as usize];
    for y in 0..h {
        for x in 0..w {
            let off = ((y * w + x) * 4) as usize;
            src_rgba[off] = ((x * 4) & 255) as u8;
            src_rgba[off + 1] = ((y * 4) & 255) as u8;
            src_rgba[off + 2] = (((x + y) * 2) & 255) as u8;
            src_rgba[off + 3] = 255;
        }
    }

    let gpu_frame = svc
        .render_frame(
            &src_rgba,
            w,
            h,
            Some(&mapped),
            None,
            true,
            &CancelToken::new(),
        )
        .expect("GPU 主路渲染 LUT 失败");
    assert!(
        gpu_frame.backend_label.contains("GPU") || gpu_frame.backend_label.contains("D3D11"),
        "预期命中 GPU 主路，实际：{} ({:?})",
        gpu_frame.backend_label,
        gpu_frame.fallback_reason
    );
    let gpu_out = gpu_frame.preview_bgra.expect("GPU 应产出成片 BGRA");

    let cpu_frame = svc
        .render_frame(
            &src_rgba,
            w,
            h,
            Some(&mapped),
            None,
            false,
            &CancelToken::new(),
        )
        .expect("CPU 对照路径渲染 LUT 失败");
    let cpu_out = cpu_frame.preview_bgra.expect("CPU 应产出成片 BGRA");

    assert_eq!(gpu_out.len(), cpu_out.len());
    let max_diff = gpu_out
        .iter()
        .zip(cpu_out.iter())
        .map(|(&a, &b)| a.abs_diff(b))
        .max()
        .unwrap_or(0);
    assert!(
        max_diff <= 1,
        "GPU 与 CPU 3D LUT 单通道最大偏差超过 1 LSB：实际 {max_diff}"
    );
    let scope = gpu_frame.scope.expect("GPU 帧应附带 ΔY/ΔC 示波器统计");
    assert!(!scope.summary.is_empty());
    eprintln!(
        "GPU-vs-CPU LUT parity ok: backend={} gpu_ms={:.2} cpu_ms={:.2} max_diff={max_diff} scope={}",
        gpu_frame.backend_label, gpu_frame.elapsed_ms, cpu_frame.elapsed_ms, scope.summary
    );
}

#[test]
#[ignore = "需要 ABI 2 DLL 与 warm-grade.cube 测试样本"]
fn real_lut_export_checks_rgb_point_counts() {
    let service = LutSplitService::new(load_real_backend());
    let source = service
        .load_cube(r"D:\muse\perf-test-lib\_perf\warm-grade.cube")
        .expect("读取测试 LUT");
    let path = fresh_temp_dir("lut-export").join("original-17.cube");
    let params = LutPreviewParams {
        mode: "original".into(),
        ..Default::default()
    };
    let output = service
        .export_cube(&source, &params, Some(17), 0, 9, &path, CancelToken::new())
        .expect("导出及回读校验");
    let checked = service.load_cube(&output).expect("重读已发布的 LUT");
    assert_eq!(checked.size, 17);
    assert_eq!(checked.values_f32.len(), 17 * 17 * 17 * 3);
}
