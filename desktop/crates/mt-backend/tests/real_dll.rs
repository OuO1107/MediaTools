#![allow(unsafe_code)]
#![allow(clippy::unwrap_used)]

use mt_backend::{Backend, BackendError, BackendExt, CallControl, CancelToken, NativeBackend};
use mt_contract::format::{
    FormatCatalogTargets, FormatCatalogTargetsRequest, FormatConvert, FormatConvertProgress,
    FormatConvertRequest, FormatConvertTarget,
};
use mt_contract::settings::{
    SettingsAccentNormalize, SettingsAccentNormalizeRequest, SettingsStoreCommit,
    SettingsStoreCommitRequest, SettingsStoreRead, SettingsStoreReadRequest,
};
use serde_json::{Value, json};
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::time::{SystemTime, UNIX_EPOCH};

fn real_dll_from_env() -> PathBuf {
    let raw = std::env::var("MT_BACKEND_DLL")
        .expect("请设置环境变量 MT_BACKEND_DLL 指向真实 rust_lut_backend.dll");
    PathBuf::from(raw)
}

#[cfg(windows)]
fn process_working_set_bytes() -> Option<usize> {
    use std::ffi::c_void;
    #[repr(C)]
    #[derive(Default)]
    struct ProcessMemoryCounters {
        cb: u32,
        page_fault_count: u32,
        peak_working_set_size: usize,
        working_set_size: usize,
        quota_peak_paged_pool_usage: usize,
        quota_paged_pool_usage: usize,
        quota_peak_non_paged_pool_usage: usize,
        quota_non_paged_pool_usage: usize,
        pagefile_usage: usize,
        peak_pagefile_usage: usize,
    }
    type GetCurrentProcessFn = unsafe extern "system" fn() -> *mut c_void;
    type GetProcessMemoryInfoFn =
        unsafe extern "system" fn(*mut c_void, *mut ProcessMemoryCounters, u32) -> i32;

    unsafe {
        let k32 = libloading::Library::new("kernel32.dll").ok()?;
        let get_proc: libloading::Symbol<'_, GetCurrentProcessFn> =
            k32.get(b"GetCurrentProcess\0").ok()?;
        let get_mem: libloading::Symbol<'_, GetProcessMemoryInfoFn> =
            k32.get(b"K32GetProcessMemoryInfo\0").ok()?;
        let mut counters = ProcessMemoryCounters {
            cb: std::mem::size_of::<ProcessMemoryCounters>() as u32,
            ..Default::default()
        };
        let ok = get_mem(get_proc(), &mut counters, counters.cb);
        if ok != 0 {
            Some(counters.working_set_size)
        } else {
            None
        }
    }
}

#[cfg(not(windows))]
fn process_working_set_bytes() -> Option<usize> {
    None
}

fn temp_test_dir(tag: &str) -> PathBuf {
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap()
        .as_nanos();
    let dir = std::env::temp_dir().join(format!("mt-real-dll-{tag}-{stamp}"));
    fs::create_dir_all(&dir).unwrap();
    dir
}

/// FOUNDATION §6.1 真实 DLL 六项往返验收：
/// 设 MT_BACKEND_DLL 后用 `cargo test -p mt-backend --test real_dll -- --ignored --nocapture` 运行。
#[test]
#[ignore = "需要真实 rust_lut_backend.dll（设置 MT_BACKEND_DLL）"]
fn real_dll_six_point_roundtrip() {
    let dll = real_dll_from_env();

    // 1. 版本等于 2；不存在路径返回 Load 错误不崩溃
    let missing = dll
        .parent()
        .unwrap()
        .join("nonexistent_rust_lut_backend.dll");
    assert!(matches!(
        unsafe { NativeBackend::load(&missing) },
        Err(BackendError::Load(_))
    ));
    let backend = unsafe { NativeBackend::load(&dll) }.expect("load real DLL ABI=2");

    // 2. settings.accent.normalize 与 format.catalog.targets 正常解析为 2.4 类型
    let accent = backend
        .call::<SettingsAccentNormalize>(
            &SettingsAccentNormalizeRequest {
                input: Some(" #0078d4 ".to_string()),
                fallback: None,
            },
            &CallControl::new(),
        )
        .expect("accent normalize");
    assert_eq!(accent.value, "#0078D4");

    let targets = backend
        .call::<FormatCatalogTargets>(
            &FormatCatalogTargetsRequest {
                category: "audio".to_string(),
            },
            &CallControl::new(),
        )
        .expect("format targets");
    assert!(
        targets
            .targets
            .iter()
            .any(|t| t.id == "flac" && t.is_lossless)
    );

    // 3. settings.store.commit 写入临时目录并保留未知字段
    let dir = temp_test_dir("settings");
    let settings_path = dir.join("settings.json");
    let candidate = json!({
        "Version": 1,
        "ThemeMode": "Dark",
        "CustomAccentColor": "#0078D4",
        "UnknownFutureFieldFromOldOrNew": { "keepMe": 42, "tag": "中文保留" }
    })
    .to_string();
    let committed = backend
        .call::<SettingsStoreCommit>(
            &SettingsStoreCommitRequest {
                path: settings_path.to_string_lossy().to_string(),
                candidate_json: candidate,
                baseline_json: None,
                default_json: json!({"Version": 1}).to_string(),
            },
            &CallControl::new(),
        )
        .expect("settings commit");
    let committed_val: Value = serde_json::from_str(&committed.json).unwrap();
    assert_eq!(
        committed_val["UnknownFutureFieldFromOldOrNew"]["keepMe"],
        42
    );

    let read_back = backend
        .call::<SettingsStoreRead>(
            &SettingsStoreReadRequest {
                path: settings_path.to_string_lossy().to_string(),
            },
            &CallControl::new(),
        )
        .expect("settings read");
    assert!(read_back.exists);
    let read_val: Value = serde_json::from_str(read_back.json.as_deref().unwrap()).unwrap();
    assert_eq!(
        read_val["UnknownFutureFieldFromOldOrNew"]["tag"],
        "中文保留"
    );
    let _ = fs::remove_dir_all(&dir);

    // 4. 未知操作返回 Failed
    let unknown = backend
        .call_raw("unknown.op.check", json!({}), &[], &CallControl::new())
        .expect_err("unknown op fails");
    match unknown {
        BackendError::Failed { message, .. } => {
            assert!(
                message.contains("未知后端操作"),
                "unexpected msg: {message}"
            );
        }
        other => panic!("unexpected error: {other:?}"),
    }

    // 5. format.convert：正常收到进度 + 中途取消无 .mtconv_ / .mtconv-stage- 残留
    let ffmpeg = std::env::var("MT_TEST_FFMPEG")
        .unwrap_or_else(|_| "D:\\muse\\ffmpeg-801-bin\\ffmpeg.exe".to_string());
    let sample_audio = std::env::var("MT_TEST_AUDIO").unwrap_or_else(|_| {
        "D:\\muse\\perf-test-lib\\_perf\\rust-svc-20261230\\input\\wave-test.wav".to_string()
    });
    if Path::new(&ffmpeg).is_file() && Path::new(&sample_audio).is_file() {
        let conv_dir = temp_test_dir("convert");

        // 5a. 完整转换收进度
        let out_ok = conv_dir.join("out_ok.flac");
        let progress_hits = AtomicUsize::new(0);
        let progress_cb = |v: Value| {
            if serde_json::from_value::<FormatConvertProgress>(v).is_ok() {
                progress_hits.fetch_add(1, Ordering::SeqCst);
            }
        };
        let ok_resp = backend
            .call::<FormatConvert>(
                &FormatConvertRequest {
                    source_path: sample_audio.clone(),
                    category: "audio".to_string(),
                    target: FormatConvertTarget {
                        id: "flac".to_string(),
                        extension: ".flac".to_string(),
                        short_name: "FLAC".to_string(),
                        is_lossless: true,
                        is_audio_extraction: false,
                    },
                    final_path: out_ok.to_string_lossy().to_string(),
                    ffmpeg_path: ffmpeg.clone(),
                    stream_info: None,
                },
                &CallControl::with_progress(CancelToken::new(), &progress_cb),
            )
            .expect("convert ok");
        assert!(ok_resp.result.success && ok_resp.result.published);
        assert!(out_ok.is_file());
        assert!(
            progress_hits.load(Ordering::SeqCst) >= 1,
            "未收到任何转换进度"
        );

        // 5b. 收到首条进度时立即取消，验证输出目录无残留临时文件
        let out_cancel = conv_dir.join("out_cancel.flac");
        let cancel_tok = CancelToken::new();
        let cancel_clone = cancel_tok.clone();
        let cancel_cb = move |_v: Value| {
            cancel_clone.cancel();
        };
        let _cancel_res = backend.call::<FormatConvert>(
            &FormatConvertRequest {
                source_path: sample_audio,
                category: "audio".to_string(),
                target: FormatConvertTarget {
                    id: "flac".to_string(),
                    extension: ".flac".to_string(),
                    short_name: "FLAC".to_string(),
                    is_lossless: true,
                    is_audio_extraction: false,
                },
                final_path: out_cancel.to_string_lossy().to_string(),
                ffmpeg_path: ffmpeg,
                stream_info: None,
            },
            &CallControl::with_progress(cancel_tok, &cancel_cb),
        );
        let leftovers: Vec<String> = fs::read_dir(&conv_dir)
            .unwrap()
            .filter_map(|e| e.ok())
            .map(|e| e.file_name().to_string_lossy().to_string())
            .filter(|n| n.starts_with(".mtconv"))
            .collect();
        assert!(
            leftovers.is_empty(),
            "取消后残留临时文件/目录：{leftovers:?}"
        );
        let _ = fs::remove_dir_all(&conv_dir);
    } else {
        panic!("测试 ffmpeg({ffmpeg}) 或测试音频({sample_audio}) 不存在，无法执行第 5 项验收");
    }

    // 6. 连续调用 10,000 次检查零泄漏/内存不持续上涨（记录前后 WorkingSetSize）
    // 先预热 200 次，排除首次加载/分配器的基线抖动
    for i in 0..200u32 {
        let _ = backend
            .call::<SettingsAccentNormalize>(
                &SettingsAccentNormalizeRequest {
                    input: Some(format!("#{:06X}", i & 0xFFFFFF)),
                    fallback: None,
                },
                &CallControl::new(),
            )
            .expect("warmup call ok");
    }
    let ws_before = process_working_set_bytes();
    let t0 = std::time::Instant::now();
    for i in 0..10_000u32 {
        let out = backend
            .call::<SettingsAccentNormalize>(
                &SettingsAccentNormalizeRequest {
                    input: Some(format!("#{:06X}", i & 0xFFFFFF)),
                    fallback: None,
                },
                &CallControl::new(),
            )
            .expect("10k call ok");
        assert_eq!(out.value.len(), 7);
    }
    let elapsed = t0.elapsed();
    let ws_after = process_working_set_bytes();
    if let (Some(before), Some(after)) = (ws_before, ws_after) {
        let delta_kib = (after as isize - before as isize) as f64 / 1024.0;
        eprintln!(
            "real_dll_six_point_roundtrip: 10,000 次往返耗时 {:.2}s；WorkingSet {:.2} MiB -> {:.2} MiB (delta {:+.1} KiB)",
            elapsed.as_secs_f64(),
            before as f64 / (1024.0 * 1024.0),
            after as f64 / (1024.0 * 1024.0),
            delta_kib
        );
        // 10,000 次普通短 JSON 往返工作集增幅应远低于 8 MiB
        assert!(
            after.saturating_sub(before) < 8 * 1024 * 1024,
            "10,000 次调用后工作集异常上涨：{delta_kib:+.1} KiB"
        );
    }
    eprintln!("real_dll_six_point_roundtrip: 全部 6 项通过（含 10,000 次连续往返）");
}
