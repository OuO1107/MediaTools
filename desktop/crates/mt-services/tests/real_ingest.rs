//! 真实 DLL 收卡回归。所有可写路径都在本次创建的隔离目录内。
use mt_backend::{CancelToken, NativeBackend};
use mt_platform::PlatformBundle;
use mt_services::{IngestEvent, IngestService, SettingsService};
use sha2::{Digest, Sha256};
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::Arc;

const PHOTO: &str =
    r"D:\muse\perf-test-lib\SorterInput\images\design\renders\img_1080p_0002_0102.jpg";
const VIDEO: &str =
    r"D:\muse\perf-test-lib\SorterInput\videos\clips\2026-11\screen-rec\clip_003.mp4";

struct Fixture {
    root: PathBuf,
    source: PathBuf,
    dest: PathBuf,
    service: IngestService,
    settings: SettingsService,
}

impl Fixture {
    fn new() -> Self {
        let dll = std::env::var("MT_BACKEND_DLL").expect("请设置 MT_BACKEND_DLL");
        let backend =
            Arc::new(NativeBackend::load_verified(Path::new(&dll)).expect("校验 DLL ABI"));
        let isolated = std::env::var_os("MEDIATOOLS_TEST_ROOT")
            .map(PathBuf::from)
            .unwrap_or_else(std::env::temp_dir);
        assert!(isolated.is_absolute() && isolated.is_dir());
        // DLL 以 Windows 扩展路径打开文件。统一来自 Git Bash 的正斜杠。
        let isolated: PathBuf = isolated.components().collect();
        let root = isolated.join(format!("mt-real-ingest-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&root).expect("新建隔离目录");
        let platform = PlatformBundle::fake(root.clone());
        let source = root.join("原卡");
        let dest = root.join("素材");
        fs::create_dir_all(source.join("DCIM")).expect("相机目录");
        fs::create_dir(&dest).expect("目标目录");
        fs::copy(PHOTO, source.join("DCIM/照片.jpg")).expect("复制测试照片");
        fs::create_dir_all(platform.paths.config_dir()).expect("隔离设置目录");
        let settings = SettingsService::new(backend.clone(), platform.clone());
        settings.load_on_startup();
        Self {
            root,
            source,
            dest,
            service: IngestService::new(backend, platform),
            settings,
        }
    }

    fn latest(&self) -> mt_contract::ingest::IngestManifestLoadResponse {
        self.service
            .load_latest_manifest()
            .expect("清单回读")
            .expect("存在记录")
    }
}

impl Drop for Fixture {
    fn drop(&mut self) {
        if !std::thread::panicking() {
            fs::remove_dir_all(&self.root).expect("清理本次隔离目录");
        } else {
            eprintln!("失败现场 {}", self.root.display());
        }
    }
}

#[test]
#[ignore = "需要 MT_BACKEND_DLL 和 perf-test-lib"]
fn real_copy_verify_restore_and_repair() {
    let f = Fixture::new();
    let svc = &f.service;
    let src = f.source.to_str().expect("源路径");
    let dest = f.dest.to_str().expect("目标路径");
    fs::copy(VIDEO, f.source.join("视频.mp4")).expect("复制测试视频");
    for name in [
        ".nomedia",
        "DCIM/旁车.XML",
        "PRIVATE/M4ROOT/THMBNL/缩略图.JPG",
    ] {
        let file = f.source.join(name);
        fs::create_dir_all(file.parent().expect("目录")).expect("创建子目录");
        fs::copy(PHOTO, file).expect("准备跳过项");
    }
    let scan = svc
        .scan_card(src, true, CancelToken::new())
        .expect("开启 XML");
    assert!(scan.complete);
    assert_eq!(scan.entries.len(), 3);
    let summary = svc
        .run_copy_session(src, dest, false, CancelToken::new(), &|_| {})
        .expect("拷贝");
    assert_eq!(
        (summary.copied_count, summary.failed_count),
        (2, 0),
        "{summary:?}"
    );
    assert_eq!(
        (
            summary.skipped_xml,
            summary.skipped_thumbnails,
            summary.skipped_system
        ),
        (1, 1, 1)
    );
    assert_eq!(fs::read_dir(&f.dest).expect("目的地").count(), 2);
    let manifest = f.latest();
    assert!(
        manifest.all_copied && !manifest.all_verified && manifest.owned,
        "{manifest:?}"
    );
    let mut rows = IngestService::manifest_to_rows(&manifest);
    assert_eq!(
        svc.verify_session(&mut rows, CancelToken::new(), &|_| {}),
        Ok((2, 0))
    );
    let verified = f.latest();
    assert!(verified.all_verified, "{verified:?}");
    let mut total = 0;
    for row in &verified.files {
        let original = fs::read(if row.destination.ends_with("jpg") {
            PHOTO
        } else {
            VIDEO
        })
        .expect("原始测试样本");
        assert_eq!(fs::read(&row.source).expect("原卡保留"), original);
        assert_eq!(fs::read(&row.destination).expect("落盘字节"), original);
        let digest: String = Sha256::digest(&original)
            .iter()
            .map(|byte| format!("{byte:02X}"))
            .collect();
        assert_eq!(row.source_sha256, digest);
        assert_eq!(row.destination_sha256, digest);
        total += original.len() as u64;
        eprintln!(
            "{} {} bytes SHA256={digest}",
            row.relative_path,
            original.len()
        );
    }
    assert_eq!(summary.total_bytes, total);
    let target = f.dest.join("照片.jpg");
    fs::write(&target, b"broken").expect("模拟副本损坏");
    assert_eq!(
        svc.verify_session(&mut rows, CancelToken::new(), &|_| {}),
        Ok((1, 1))
    );
    assert!(!f.latest().all_verified);
    let damaged = rows
        .iter_mut()
        .find(|r| r.state == "Corrupt")
        .expect("识别损坏");
    svc.retry_single_file(damaged, CancelToken::new())
        .expect("重拷坏副本");
    assert_eq!(
        fs::read(&damaged.corrupt_backup).expect("保留坏副本"),
        b"broken"
    );
    assert_eq!(
        svc.verify_session(&mut rows, CancelToken::new(), &|_| {}),
        Ok((2, 0))
    );
    assert!(f.latest().all_verified);
}

#[test]
#[ignore = "需要 MT_BACKEND_DLL 和 perf-test-lib"]
fn real_conflict_cancel_and_failed_scan() {
    let f = Fixture::new();
    let src = f.source.to_str().expect("源目录");
    let dest = f.dest.to_str().expect("目标目录");
    let svc = &f.service;
    let target = f.dest.join("照片.jpg");
    fs::write(&target, b"existing").expect("同名文件");
    let mut summary = svc
        .run_copy_session(src, dest, false, CancelToken::new(), &|_| {})
        .expect("冲突批次");
    assert_eq!((summary.copied_count, summary.failed_count), (0, 1));
    assert_eq!(f.latest().files[0].state, "Conflict");
    assert!(
        svc.retry_single_file(&mut summary.files[0], CancelToken::new())
            .is_err()
    );
    assert_eq!(fs::read(&target).expect("原目标保留"), b"existing");
    fs::remove_file(&target).expect("解除本次构造的冲突");
    svc.retry_single_file(&mut summary.files[0], CancelToken::new())
        .expect("重试");
    assert!(f.latest().all_copied);
    let cancel = CancelToken::new();
    let second = f.root.join("取消");
    let cancelled = svc
        .run_copy_session(
            src,
            &second.to_string_lossy(),
            false,
            cancel.clone(),
            &|event| {
                if matches!(event, IngestEvent::FileProgress { .. }) {
                    cancel.cancel();
                }
            },
        )
        .expect("取消批次");
    assert!(cancelled.cancelled && f.latest().cancelled);
    assert_ne!(summary.manifest_path, cancelled.manifest_path);
    assert!(Path::new(&summary.manifest_path).is_file());
    assert_eq!(fs::read_dir(second).expect("取消目录").count(), 0);
    for invalid in [f.source.join("子目录"), f.source.clone()] {
        assert!(
            svc.run_copy_session(
                src,
                &invalid.to_string_lossy(),
                false,
                CancelToken::new(),
                &|_| {}
            )
            .is_err()
        );
    }
    assert!(
        svc.run_copy_session(
            &f.root.join("不存在").to_string_lossy(),
            dest,
            false,
            CancelToken::new(),
            &|_| {}
        )
        .is_err()
    );
    assert_eq!(
        fs::read(f.source.join("DCIM/照片.jpg")).expect("保留源"),
        fs::read(PHOTO).expect("测试照片")
    );
}

#[test]
#[ignore = "需要 MT_BACKEND_DLL 和 perf-test-lib"]
fn real_destination_persists_root_only() {
    let f = Fixture::new();
    let picked = f.dest.join("2612/261231_拍摄");
    fs::create_dir_all(&picked).expect("一次性目录");
    let (root, once) = f
        .service
        .remember_destination(&f.settings, &picked.to_string_lossy())
        .expect("持久化");
    assert_eq!(Path::new(&root), f.dest);
    assert_eq!(once.as_deref(), picked.to_str());
    assert_eq!(f.settings.load_on_startup().ingest_root(), root);
    let auto = f.service.resolve_destination(
        &root,
        r"{年份}{月份}\{项目}\{日期}",
        None,
        "拍摄",
        2026,
        12,
        31,
    );
    assert_eq!(Path::new(&auto), f.dest.join("2612/拍摄/31"));
    let manual = f.service.resolve_destination(
        &root,
        r"{年份}{月份}\{年份}{月份}{日期}",
        once.as_deref(),
        "",
        2026,
        12,
        31,
    );
    assert_eq!(Path::new(&manual), picked);
}
