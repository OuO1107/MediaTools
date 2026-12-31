use mt_backend::{Backend, CallControl, CancelToken, NativeBackend};
use mt_contract::ops::names;
use mt_platform::PlatformBundle;
use mt_services::{SorterGroupMode, SorterMode, SorterScanConfig, SorterService};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::{fs, path::Path, sync::Arc};

fn hash(path: impl AsRef<Path>) -> [u8; 32] {
    Sha256::digest(fs::read(path).expect("读取测试副本")).into()
}

#[test]
#[ignore = "需真实 DLL、perf-test-lib 及 ONNX Runtime"]
fn real_sorter_roundtrip() {
    // 子进程独享 DLL 使用的状态目录，避免在并行测试里修改宿主环境。
    if std::env::var_os("MT_SORTER_TEST_CHILD").is_none() {
        let dir = std::env::temp_dir().join(format!("mt-sorter-real-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&dir).expect("创建测试目录");
        let mut cmd = std::process::Command::new(std::env::current_exe().expect("test exe"));
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            cmd.creation_flags(0x08000000);
        }
        let status = cmd
            .args([
                "--ignored",
                "--exact",
                "real_sorter_roundtrip",
                "--nocapture",
            ])
            .current_dir(&dir)
            .env("MT_SORTER_TEST_CHILD", "1")
            .env("MEDIATOOLS_TEST_ROOT", &dir)
            .env("MEDIATOOLS_SORTER_STATE", dir.join("sorter-state"))
            .status()
            .expect("运行隔离测试");
        assert!(status.success(), "保留失败现场 {}", dir.display());
        fs::remove_dir_all(dir).expect("清理自建测试目录");
        return;
    }
    let dll = std::env::var("MT_BACKEND_DLL")
        .unwrap_or_else(|_| "D:/muse/MediaTools-gpui-skeleton/backend/rust_lut_backend.dll".into());
    let backend = NativeBackend::load_verified(Path::new(&dll)).expect("加载 ABI 2 DLL");
    let base = std::env::current_dir().expect("cwd");
    let root = base.join("SorterInput");
    fs::create_dir(&root).expect("mkdir");
    let lib = Path::new("D:/muse/perf-test-lib");
    for name in ["ffmpeg.exe", "ffprobe.exe", "orientation.onnx"] {
        fs::copy(lib.join("Tools").join(name), base.join(name)).expect("工具副本");
    }
    for name in ["onnxruntime.dll", "DirectML.dll"] {
        fs::copy(
            lib.join("_perf/lutbench/bin/Release/net10.0").join(name),
            base.join(name),
        )
        .expect("运行库副本");
    }
    let mut originals = std::collections::BTreeMap::new();
    for (name, rel) in [
        ("照片.jpg", "images/design/renders/img_1080p_0002_0102.jpg"),
        ("横版.mp4", "videos/clips/2026-10/phone-a/clip_000.mp4"),
        ("测试.mp4", "videos/clips/2026-10/phone-b/clip_001.mp4"),
    ] {
        let path = root.join(name);
        fs::copy(lib.join("SorterInput").join(rel), &path).expect("复制素材");
        originals.insert(path.clone(), hash(&path));
    }
    let backend = Arc::new(backend);
    let service = SorterService::new(backend.clone(), PlatformBundle::fake(base.clone()));
    let tool = |name: &str| base.join(name).to_string_lossy().into_owned();
    let root_str = root.to_str().expect("路径");
    let mut cfg = SorterScanConfig {
        mode: SorterMode::OrientationAccurate,
        group_mode: SorterGroupMode::AutoDate,
        horizontal_folder: "横版素材".into(),
        vertical_folder: "竖版素材".into(),
        ffmpeg_path: tool("ffmpeg.exe"),
        ffprobe_path: tool("ffprobe.exe"),
        onnx_model_path: String::new(),
        onnx_runtime_path: tool("onnxruntime.dll"),
        enable_direct_ml: false,
        delete_originals_after_verify: false,
    };
    assert!(
        service
            .scan(root_str, None, &cfg, CancelToken::new())
            .expect_err("缺模型须失败")
            .contains("准确模式")
    );
    cfg.onnx_model_path = tool("orientation.onnx");
    for mode in [
        SorterMode::Extension,
        SorterMode::OrientationFast,
        SorterMode::OrientationAccurate,
    ] {
        cfg.mode = mode;
        let mut scan = service
            .scan(root_str, None, &cfg, CancelToken::new())
            .expect("扫描");
        assert_eq!(scan.counts.total(), 3);
        for item in &scan.items {
            assert_eq!(
                hash(&item.source_path),
                originals[Path::new(&item.source_path)]
            );
            assert!(Path::new(&item.target_path).starts_with(&root));
            eprintln!(
                "{mode:?} {} {} {} {}",
                item.file_name, item.probe_source, item.target_path, item.reason
            );
        }
        let run = service
            .execute_sort(root_str, &mut scan.items, &cfg, CancelToken::new())
            .expect("整理");
        assert_eq!(run.organized_count + run.review_count, 3);
        if mode != SorterMode::OrientationAccurate {
            assert_eq!(run.organized_count, 3);
        }
        for item in &scan.items {
            let src = Path::new(&item.source_path);
            if item.organized {
                assert!(!src.exists());
                if item.probe_source == "onnx_corrects_metadata_v1" {
                    assert_ne!(hash(&item.target_path), originals[src]);
                } else {
                    assert_eq!(hash(&item.target_path), originals[src]);
                }
                if mode == SorterMode::OrientationAccurate {
                    assert_eq!(
                        hash(root.join("SorterInput原素材").join(&item.file_name)),
                        originals[src]
                    );
                }
            } else {
                assert_eq!(hash(src), originals[src]);
            }
        }
        let manifest = run.manifest_path.expect("本批清单");
        assert!(Path::new(&manifest).starts_with(base.join("sorter-state")));
        assert_eq!(
            service.find_latest_manifest(root_str).as_ref(),
            Some(&manifest)
        );
        assert!(service.can_undo(&manifest).0);
        let undo = service.undo(&manifest).expect("撤销");
        assert!(undo.success, "{undo:?}");
        assert_eq!(undo.restored_count as usize, run.organized_count);
        assert!(!service.can_undo(&manifest).0);
        for item in &scan.items {
            assert_eq!(
                hash(&item.source_path),
                originals[Path::new(&item.source_path)]
            );
            if item.organized {
                assert!(!Path::new(&item.target_path).exists());
            }
        }
        eprintln!(
            "{mode:?} organized={} review={} restored={} SHA256 OK",
            run.organized_count, run.review_count, undo.restored_count
        );
        if mode == SorterMode::OrientationAccurate {
            assert!(scan.items.iter().filter(|i| i.is_video).all(|i| {
                i.probe_source.starts_with("onnx_")
                    || i.probe_source == "visual_low_confidence_review"
                    || i.probe_source == "visual_conflict_review"
            }));
            let json: serde_json::Value = serde_json::from_str(&run.json_report).expect("方向报告");
            assert_eq!(json["summary"]["frames_used"], 6);
            eprintln!(
                "准确模式核验 {} 帧，修正 {} 条",
                json["summary"]["frames_used"], json["summary"]["rotation_fixed"]
            );
        }
    }
    // 用测试副本模拟旧版原位修正清单。当前整理必须只修正临时副本，原件归档哈希保持不变。
    let source = root.join("横版.mp4");
    let call = |op: &str, payload: Value| {
        backend
            .call_raw(op, payload, &[], &CallControl::new())
            .expect("旧版 Rotate 清单")
    };
    let mut edit = call(
        names::ORIENT_ROTATION_PREPARE,
        json!({"path":source,"targetRotation":90}),
    )["edit"]
        .take();
    if edit["originalRotation"] == 90 || edit.is_null() {
        edit = call(
            names::ORIENT_ROTATION_PREPARE,
            json!({"path":source,"targetRotation":0}),
        )["edit"]
            .take();
    }
    let matrix =
        mt_services::lut_service::decode_base64(edit["originalMatrix"].as_str().expect("原始矩阵"))
            .expect("矩阵解码");
    let matrix_hex = matrix
        .iter()
        .map(|b| format!("{b:02x}"))
        .collect::<String>();
    let identities = call(
        names::ORIENT_ROTATION_IDENTITIES,
        json!({
            "path":source, "matrixOffset":edit["matrixOffset"], "targetMatrix":edit["targetMatrix"]
        }),
    );
    let session = call(
        names::SORTSTATE_MANIFEST_CREATE,
        json!({"root":root,"isolated":true,"testRoot":base}),
    );
    let id = &session["sessionId"];
    let entry = call(
        names::SORTSTATE_MANIFEST_BEGIN_ROTATION,
        json!({
            "sessionId":id, "source":source, "originalRotation":edit["originalRotation"],
            "targetRotation":edit["targetRotation"], "originalMatrixHex":matrix_hex,
            "beforeLength":identities["before"]["length"], "beforeSha256":identities["before"]["sha256"],
            "afterLength":identities["after"]["length"], "afterSha256":identities["after"]["sha256"]
        }),
    );
    call(
        names::ORIENT_ROTATION_APPLY,
        json!({"path":source, "edit":edit}),
    );
    assert_ne!(hash(&source), originals[&source]);
    call(
        names::SORTSTATE_MANIFEST_MARK,
        json!({"sessionId":id, "entryId":entry["value"], "state":"Applied"}),
    );
    call(
        names::SORTSTATE_MANIFEST_FINISH,
        json!({"sessionId":id, "success":true}),
    );
    call(names::SORTSTATE_MANIFEST_DISPOSE, json!({"sessionId":id}));
    let undo = service
        .undo(session["path"].as_str().expect("清单路径"))
        .expect("撤销原位旋转");
    assert!(undo.success, "{undo:?}");
    assert_eq!(undo.rotation_restored_count, 1);
    assert_eq!(hash(&source), originals[&source]);
    eprintln!("legacy action=rotate restored=1 SHA256 OK");
}
