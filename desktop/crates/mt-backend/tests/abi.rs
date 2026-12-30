#![allow(unsafe_code)]
#![allow(clippy::unwrap_used)]

use libloading::Library;
use mt_backend::{Backend, BackendError, CallControl, CancelToken, FrameBackend, NativeBackend};
use serde_json::{Value, json};
use std::num::NonZeroU64;
use std::path::PathBuf;
use std::process::Command;
use std::sync::OnceLock;
use std::sync::atomic::{AtomicUsize, Ordering};

fn fake_dll_path() -> PathBuf {
    static BUILT: OnceLock<PathBuf> = OnceLock::new();
    BUILT
        .get_or_init(|| {
            let manifest = PathBuf::from(env!("CARGO_MANIFEST_DIR"));
            let desktop = manifest.parent().unwrap().parent().unwrap();
            let status = Command::new("cargo")
                .args(["build", "-p", "mt-fake-dll"])
                .current_dir(desktop)
                .status()
                .expect("build mt-fake-dll");
            assert!(status.success(), "mt-fake-dll build failed");
            let file_name = if cfg!(windows) {
                "mt_fake_dll.dll"
            } else if cfg!(target_os = "macos") {
                "libmt_fake_dll.dylib"
            } else {
                "libmt_fake_dll.so"
            };
            let target_dir = std::env::var_os("CARGO_TARGET_DIR")
                .map(PathBuf::from)
                .unwrap_or_else(|| desktop.join("target"));
            let path = target_dir.join("debug").join(file_name);
            assert!(path.is_file(), "fake dll missing at {}", path.display());
            path
        })
        .clone()
}

fn active_buffers(dll_path: &PathBuf) -> usize {
    unsafe {
        let lib = Library::new(dll_path).expect("open fake dll");
        let f: libloading::Symbol<'_, unsafe extern "C" fn() -> usize> = lib
            .get(b"mt_fake_active_buffers\0")
            .expect("counter export");
        f()
    }
}

#[test]
fn ffi_five_hard_rules_and_zero_buffer_leak() {
    let dll = fake_dll_path();
    let backend = unsafe { NativeBackend::load(&dll) }.expect("load fake dll");

    // 1. 中文往返 + 空二进制（规则 2：空二进制传空指针和长度 0）
    let res = backend
        .call_raw(
            "fake.echo",
            json!({"text": "中文往返校验"}),
            &[],
            &CallControl::new(),
        )
        .expect("echo ok");
    assert_eq!(res["echo"]["text"], "中文往返校验");
    assert_eq!(res["binaryLen"], 0);

    // 非空二进制
    let res_bin = backend
        .call_raw("fake.echo", json!({}), &[10, 20, 30], &CallControl::new())
        .expect("echo bin");
    assert_eq!(res_bin["binaryLen"], 3);
    assert_eq!(res_bin["binarySum"], 60);

    // 2. 批次部分失败保留 partial
    let err = backend
        .call_raw("fake.partial.batch", json!({}), &[], &CallControl::new())
        .expect_err("partial batch fails");
    match err {
        BackendError::Failed { message, partial } => {
            assert_eq!(message, "部分失败");
            let items = partial.expect("partial").get("items").unwrap().clone();
            assert_eq!(items[0]["ok"], true);
            assert_eq!(items[0]["data"]["name"], "中文成功");
            assert_eq!(items[1]["ok"], false);
        }
        other => panic!("unexpected: {other:?}"),
    }

    // 3. 多线程并发进度回调（规则 4）
    let progress_count = AtomicUsize::new(0);
    let cb = |_v: Value| {
        progress_count.fetch_add(1, Ordering::SeqCst);
    };
    let parallel_res = backend
        .call_raw(
            "fake.parallel.progress",
            json!({}),
            &[],
            &CallControl::with_progress(CancelToken::new(), &cb),
        )
        .expect("parallel progress ok");
    assert_eq!(parallel_res["reported"], 20);
    assert_eq!(progress_count.load(Ordering::SeqCst), 20);

    // 4. 取消与超时保留 partial
    let cancel = CancelToken::new();
    cancel.cancel();
    let cancel_err = backend
        .call_raw(
            "fake.echo",
            json!({}),
            &[],
            &CallControl::with_cancel(cancel),
        )
        .expect_err("cancelled");
    assert!(matches!(
        cancel_err,
        BackendError::Cancelled { partial: Some(_) }
    ));

    let timeout = CancelToken::new();
    timeout.time_out();
    let timeout_err = backend
        .call_raw(
            "fake.echo",
            json!({}),
            &[],
            &CallControl::with_cancel(timeout),
        )
        .expect_err("timed out");
    assert!(matches!(
        timeout_err,
        BackendError::TimedOut { partial: Some(_) }
    ));

    // 5. 回调 panic 拦截并返回 3，不穿过 FFI（规则 3）
    let panic_cb = |_v: Value| {
        panic!("intentional callback panic across FFI");
    };
    let panic_err = backend
        .call_raw(
            "fake.parallel.progress",
            json!({}),
            &[],
            &CallControl::with_progress(CancelToken::new(), &panic_cb),
        )
        .expect_err("callback panic caught");
    assert!(matches!(panic_err, BackendError::Callback));

    // 坏进度 JSON 也转为 Callback 错误
    let noop_cb = |_v: Value| {};
    let bad_json_err = backend
        .call_raw(
            "fake.bad.progress.json",
            json!({}),
            &[],
            &CallControl::with_progress(CancelToken::new(), &noop_cb),
        )
        .expect_err("bad progress json");
    assert!(matches!(bad_json_err, BackendError::Callback));

    // 6. 非零状态码路径也必须释放缓冲（规则 1）
    let status_err = backend
        .call_raw("fake.status.error", json!({}), &[], &CallControl::new())
        .expect_err("status error");
    assert!(matches!(status_err, BackendError::Status(-9)));

    // 7. 帧拷贝通道
    let mut frame = vec![0u8; 16];
    backend
        .copy_frame(NonZeroU64::new(5).unwrap(), &mut frame)
        .expect("copy frame ok");
    assert_eq!(frame[0], 5);
    assert_eq!(frame[15], 20);
    let missing_frame = backend
        .copy_frame(NonZeroU64::new(999).unwrap(), &mut frame)
        .expect_err("missing session");
    assert!(matches!(missing_frame, BackendError::Status(-2)));

    // 8. 相对路径与不存在路径返回 Load 错误
    assert!(matches!(
        unsafe { NativeBackend::load(std::path::Path::new("relative.dll")) },
        Err(BackendError::Load(_))
    ));
    let missing_abs = dll.parent().unwrap().join("definitely_missing_backend.dll");
    assert!(matches!(
        unsafe { NativeBackend::load(&missing_abs) },
        Err(BackendError::Load(_))
    ));

    // 9. 缓冲释放计数必须严格归零（规则 1）
    assert_eq!(active_buffers(&dll), 0, "FFI 响应缓冲区未全部释放");
}
