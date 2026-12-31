use gpui_kit::RenderImage;
use image::{Frame, RgbaImage};
use mt_backend::CancelToken;
use mt_services::{CubeLutData, DeltaScopeStats, LutSplitService};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex, mpsc};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

/// 将预乘 BGRA8 像素缓冲包装为 GPUI `RenderImage`（零多余拷贝）。
pub fn bgra_to_render_image(width: u32, height: u32, bgra: Vec<u8>) -> Option<Arc<RenderImage>> {
    if width == 0 || height == 0 {
        return None;
    }
    let img = RgbaImage::from_raw(width, height, bgra)?;
    Some(Arc::new(RenderImage::new(vec![Frame::new(img)])))
}

/// 单槽覆盖邮箱内的一帧完整产出（原图 + 分离效果 + 遥测）。
#[derive(Clone)]
pub struct VideoFramePacket {
    pub seq: u64,
    pub width: u32,
    pub height: u32,
    pub original: Arc<RenderImage>,
    pub preview: Option<Arc<RenderImage>>,
    pub position_ms: i64,
    pub duration_ms: i64,
    pub render_ms: f64,
    pub backend_label: String,
    pub fallback_reason: Option<String>,
    pub scope: Option<DeltaScopeStats>,
    pub eof: bool,
    pub error: Option<String>,
}

/// 发送给后台 `libmpv` 播放线程的控制指令。
pub enum PlayerCmd {
    SetPaused(bool),
    SeekMs(i64),
    StepFrame(i32),
    UpdateLut {
        mapped: Option<Arc<CubeLutData>>,
        base_slog3: Option<Arc<CubeLutData>>,
    },
    RefreshCurrent,
    Stop,
}

/// 跨线程单槽最新帧邮箱（生产线程覆写旧槽，UI 线程 `on_next_frame` 取走并 `window.drop_image` 释放旧帧）。
pub struct PlaybackMailbox {
    pub latest: Mutex<Option<VideoFramePacket>>,
    pub playing: AtomicBool,
    pub stopped: AtomicBool,
    pub duration_ms: Mutex<i64>,
    pub fps: Mutex<f64>,
}

impl PlaybackMailbox {
    fn new(duration_ms: i64, fps: f64) -> Self {
        Self {
            latest: Mutex::new(None),
            playing: AtomicBool::new(false),
            stopped: AtomicBool::new(false),
            duration_ms: Mutex::new(duration_ms),
            fps: Mutex::new(fps),
        }
    }

    pub fn take_latest(&self) -> Option<VideoFramePacket> {
        self.latest.lock().ok().and_then(|mut g| g.take())
    }

    pub fn is_playing(&self) -> bool {
        self.playing.load(Ordering::Acquire)
    }

    pub fn is_stopped(&self) -> bool {
        self.stopped.load(Ordering::Acquire)
    }
}

/// `libmpv` + D3D11 GPU 3D LUT 实时播放控制器（配方 J 落地实现）。
/// 严格遵循 D4：只走 `libmpv`，缺失时不回退 FFmpeg 播放。
pub struct MpvPlaybackController {
    pub mailbox: Arc<PlaybackMailbox>,
    cmd_tx: mpsc::Sender<PlayerCmd>,
    cancel: CancelToken,
    worker: Option<JoinHandle<()>>,
}

impl MpvPlaybackController {
    #[allow(clippy::too_many_arguments)]
    pub fn start(
        lut_service: Arc<LutSplitService>,
        mpv_dll_path: String,
        video_path: String,
        render_width: u32,
        render_height: u32,
        duration_ms: i64,
        fps: f64,
        initial_mapped: Option<Arc<CubeLutData>>,
        initial_base_slog3: Option<Arc<CubeLutData>>,
    ) -> Self {
        let mailbox = Arc::new(PlaybackMailbox::new(duration_ms.max(0), fps.max(1.0)));
        let (cmd_tx, cmd_rx) = mpsc::channel::<PlayerCmd>();
        let cancel = CancelToken::new();

        let mb_bg = mailbox.clone();
        let cancel_bg = cancel.clone();

        let worker = std::thread::Builder::new()
            .name("mt-mpv-lut-player".to_string())
            .spawn(move || {
                run_mpv_loop(
                    lut_service,
                    mpv_dll_path,
                    video_path,
                    render_width.max(64),
                    render_height.max(64),
                    initial_mapped,
                    initial_base_slog3,
                    mb_bg,
                    cmd_rx,
                    cancel_bg,
                );
            })
            .ok();

        Self {
            mailbox,
            cmd_tx,
            cancel,
            worker,
        }
    }

    pub fn set_paused(&self, paused: bool) {
        self.mailbox.playing.store(!paused, Ordering::Release);
        let _ = self.cmd_tx.send(PlayerCmd::SetPaused(paused));
    }

    pub fn seek_ms(&self, ms: i64) {
        let _ = self.cmd_tx.send(PlayerCmd::SeekMs(ms.max(0)));
    }

    pub fn step_frame(&self, delta_frames: i32) {
        self.mailbox.playing.store(false, Ordering::Release);
        let _ = self.cmd_tx.send(PlayerCmd::StepFrame(delta_frames));
    }

    pub fn update_lut(
        &self,
        mapped: Option<Arc<CubeLutData>>,
        base_slog3: Option<Arc<CubeLutData>>,
    ) {
        let _ = self
            .cmd_tx
            .send(PlayerCmd::UpdateLut { mapped, base_slog3 });
    }

    pub fn refresh_current(&self) {
        let _ = self.cmd_tx.send(PlayerCmd::RefreshCurrent);
    }

    pub fn stop(&mut self) {
        self.mailbox.playing.store(false, Ordering::Release);
        self.mailbox.stopped.store(true, Ordering::Release);
        self.cancel.cancel();
        let _ = self.cmd_tx.send(PlayerCmd::Stop);
        if let Some(handle) = self.worker.take() {
            let _ = handle.join();
        }
    }
}

impl Drop for MpvPlaybackController {
    fn drop(&mut self) {
        self.stop();
    }
}

#[allow(clippy::too_many_arguments)]
fn run_mpv_loop(
    lut_service: Arc<LutSplitService>,
    mpv_dll_path: String,
    video_path: String,
    width: u32,
    height: u32,
    mut active_mapped: Option<Arc<CubeLutData>>,
    mut active_base: Option<Arc<CubeLutData>>,
    mailbox: Arc<PlaybackMailbox>,
    cmd_rx: mpsc::Receiver<PlayerCmd>,
    cancel: CancelToken,
) {
    // 旧后端默认在首帧后自动起播。明确暂停，使首帧预览和页面的播放键状态一致。
    let opened = lut_service
        .open_mpv(&mpv_dll_path, &video_path, width, height, None)
        .and_then(|session| {
            lut_service
                .mpv_pause(session, true)
                .inspect_err(|_| lut_service.close_player(session))?;
            Ok(session)
        });
    let session = match opened {
        Ok(s) => s,
        Err(err) => {
            if let Ok(mut g) = mailbox.latest.lock()
                && let Some(blank) = bgra_to_render_image(2, 2, vec![0u8; 16])
            {
                *g = Some(VideoFramePacket {
                    seq: 0,
                    width: 2,
                    height: 2,
                    original: blank,
                    preview: None,
                    position_ms: 0,
                    duration_ms: 0,
                    render_ms: 0.0,
                    backend_label: "libmpv 异常".to_string(),
                    fallback_reason: None,
                    scope: None,
                    eof: false,
                    error: Some(err),
                });
            }
            mailbox.stopped.store(true, Ordering::Release);
            return;
        }
    };

    // 探测真实时长与帧率（若打开前未拿到）
    if let Some(dur_s) = lut_service
        .mpv_property(session, "duration")
        .and_then(|s| s.parse::<f64>().ok())
        && dur_s > 0.0
        && let Ok(mut g) = mailbox.duration_ms.lock()
    {
        *g = (dur_s * 1000.0).round() as i64;
    }
    if let Some(fps_v) = lut_service
        .mpv_property(session, "container-fps")
        .and_then(|s| s.parse::<f64>().ok())
        && fps_v > 1.0
        && let Ok(mut g) = mailbox.fps.lock()
    {
        *g = fps_v;
    }

    let mut raw_rgba = vec![0u8; (width as usize) * (height as usize) * 4];
    let mut have_cached_raw = false;
    let mut force_render_mpv = true;
    let mut force_regrade_cached = false;
    let mut paused = true;
    let mut seq = 0u64;
    let mut last_pos_ms = 0i64;
    let mut last_pos_poll = Instant::now();

    while !mailbox.is_stopped() && cancel.status() == 0 {
        // 1. 排空控制指令队列（连续滑杆拖拽只生效最后一次 LUT）
        let mut stop_now = false;
        while let Ok(cmd) = cmd_rx.try_recv() {
            match cmd {
                PlayerCmd::SetPaused(p) => {
                    paused = p;
                    mailbox.playing.store(!p, Ordering::Release);
                    let _ = lut_service.mpv_pause(session, p);
                    if !p {
                        force_render_mpv = true;
                    }
                }
                PlayerCmd::SeekMs(ms) => {
                    last_pos_ms = ms;
                    let _ = lut_service.mpv_seek(session, ms, true);
                    force_render_mpv = true;
                }
                PlayerCmd::StepFrame(delta) => {
                    paused = true;
                    mailbox.playing.store(false, Ordering::Release);
                    let _ = lut_service.mpv_pause(session, true);
                    let fps = mailbox.fps.lock().map(|g| *g).unwrap_or(30.0).max(1.0);
                    let step_ms = ((1000.0 / fps) * delta as f64).round() as i64;
                    let dur = mailbox.duration_ms.lock().map(|g| *g).unwrap_or(0);
                    let cur = lut_service.mpv_position(session).unwrap_or(last_pos_ms);
                    let next = (cur + step_ms).clamp(0, if dur > 0 { dur } else { i64::MAX });
                    last_pos_ms = next;
                    let _ = lut_service.mpv_seek(session, next, true);
                    force_render_mpv = true;
                }
                PlayerCmd::UpdateLut { mapped, base_slog3 } => {
                    active_mapped = mapped;
                    active_base = base_slog3;
                    if have_cached_raw {
                        force_regrade_cached = true;
                    } else {
                        force_render_mpv = true;
                    }
                }
                PlayerCmd::RefreshCurrent => {
                    force_render_mpv = true;
                }
                PlayerCmd::Stop => {
                    stop_now = true;
                }
            }
        }
        if stop_now || mailbox.is_stopped() {
            break;
        }

        // 2. 等待新视频帧或按暂停态重染缓存帧
        let wait_ms = if paused && !force_render_mpv && !force_regrade_cached {
            35
        } else {
            10
        };
        let frame_ready = lut_service
            .mpv_wait(session, wait_ms, &cancel)
            .unwrap_or(false);

        let should_pull_mpv = frame_ready || force_render_mpv;
        if should_pull_mpv {
            if lut_service
                .mpv_render(session, !force_render_mpv, &cancel)
                .unwrap_or(false)
                && lut_service.copy_mpv_frame(session, &mut raw_rgba).is_ok()
            {
                have_cached_raw = true;
                force_render_mpv = false;
                force_regrade_cached = true;
            } else {
                force_render_mpv = false;
            }
        }

        if force_regrade_cached && have_cached_raw {
            force_regrade_cached = false;
            if let Ok(rendered) = lut_service.render_frame(
                &raw_rgba,
                width,
                height,
                active_mapped.as_deref(),
                active_base.as_deref(),
                true, // 永远优先 D3D11 GPU 主路
                &cancel,
            ) {
                seq += 1;
                if !paused || last_pos_poll.elapsed() >= Duration::from_millis(80) {
                    if let Some(pos) = lut_service.mpv_position(session) {
                        last_pos_ms = pos;
                    }
                    last_pos_poll = Instant::now();
                }
                let eof = !paused
                    && lut_service.mpv_property(session, "eof-reached").as_deref() == Some("yes");
                if eof {
                    paused = true;
                    mailbox.playing.store(false, Ordering::Release);
                    let _ = lut_service.mpv_pause(session, true);
                }
                let duration_ms = mailbox.duration_ms.lock().map(|g| *g).unwrap_or(0);
                if let Some(orig_img) =
                    bgra_to_render_image(rendered.width, rendered.height, rendered.original_bgra)
                {
                    let prev_img = rendered.preview_bgra.and_then(|bgra| {
                        bgra_to_render_image(rendered.width, rendered.height, bgra)
                    });
                    let pkt = VideoFramePacket {
                        seq,
                        width: rendered.width,
                        height: rendered.height,
                        original: orig_img,
                        preview: prev_img,
                        position_ms: last_pos_ms,
                        duration_ms,
                        render_ms: rendered.elapsed_ms,
                        backend_label: rendered.backend_label,
                        fallback_reason: rendered.fallback_reason,
                        scope: rendered.scope,
                        eof,
                        error: None,
                    };
                    if let Ok(mut slot) = mailbox.latest.lock() {
                        *slot = Some(pkt);
                    }
                }
            }
        }
    }

    lut_service.close_player(session);
    lut_service.release_gpu_media();
    mailbox.playing.store(false, Ordering::Release);
    mailbox.stopped.store(true, Ordering::Release);
}

#[cfg(all(windows, test))]
mod tests {
    use super::*;
    use mt_backend::NativeBackend;
    use mt_services::LutPreviewParams;
    use std::path::Path;

    fn next_frame(player: &MpvPlaybackController, deadline: Instant) -> VideoFramePacket {
        loop {
            if let Some(frame) = player.mailbox.take_latest() {
                assert!(frame.error.is_none(), "播放错误：{:?}", frame.error);
                assert_eq!(frame.backend_label, "D3D11-GPU");
                assert!(frame.fallback_reason.is_none());
                assert!(frame.preview.is_some());
                return frame;
            }
            assert!(!player.mailbox.is_stopped(), "播放线程意外退出");
            assert!(Instant::now() < deadline, "等待 libmpv 帧超时");
            std::thread::sleep(Duration::from_millis(1));
        }
    }

    #[test]
    #[ignore = "需 MT_BACKEND_DLL、MT_MPV_DLL、MT_TEST_VIDEO、MT_TEST_CUBE 和 D3D11 GPU"]
    fn real_mpv_lut_render_images_play_pause_seek_and_stop() {
        let dll = std::env::var("MT_BACKEND_DLL").expect("MT_BACKEND_DLL");
        let mpv = std::env::var("MT_MPV_DLL").expect("MT_MPV_DLL");
        let video = std::env::var("MT_TEST_VIDEO").expect("MT_TEST_VIDEO");
        let cube = std::env::var("MT_TEST_CUBE").expect("MT_TEST_CUBE");
        let backend = NativeBackend::load_verified(Path::new(&dll)).expect("加载真实 DLL");
        let service = Arc::new(LutSplitService::new(Arc::new(backend)));
        assert!(service.probe_mpv(&mpv).expect("探测 libmpv"));
        let lut = service.load_cube(&cube).expect("加载测试 LUT");
        let mapped = service
            .map_lut(&lut, &LutPreviewParams::default())
            .expect("映射 LUT");
        let mut player = MpvPlaybackController::start(
            service,
            mpv,
            video,
            1600,
            900,
            60_000,
            60.0,
            Some(Arc::new(mapped)),
            None,
        );
        let deadline = Instant::now() + Duration::from_secs(25);
        let first = next_frame(&player, deadline);
        assert_eq!((first.width, first.height), (1600, 900));
        assert!(!player.mailbox.is_playing());
        let original = first.original.as_bytes(0).expect("原图像素");
        let preview = first
            .preview
            .as_ref()
            .expect("成片")
            .as_bytes(0)
            .expect("成片像素");
        assert_eq!(original.len(), 1600 * 900 * 4);
        assert_eq!(preview.len(), original.len());
        assert!(original != preview, "LUT 应改变测试帧");

        player.set_paused(false);
        let start = Instant::now();
        let mut received = 0;
        let mut last_seq = first.seq;
        let last = loop {
            let frame = next_frame(&player, deadline);
            assert!(frame.seq > last_seq);
            last_seq = frame.seq;
            received += 1;
            if frame.position_ms >= first.position_ms + 2_000 {
                break frame;
            }
        };
        assert!(received > 1);
        assert!(original != last.original.as_bytes(0).expect("播放后原图像素"));
        eprintln!(
            "{} {}x{} seq={}..{} received={} pos={}..{}ms elapsed={:.3}s",
            last.backend_label,
            last.width,
            last.height,
            first.seq,
            last.seq,
            received,
            first.position_ms,
            last.position_ms,
            start.elapsed().as_secs_f64()
        );

        player.set_paused(true);
        player.seek_ms(5_000);
        let mut seek = next_frame(&player, deadline);
        while seek.position_ms.abs_diff(5_000) > 100 {
            seek = next_frame(&player, deadline);
        }
        assert!(!player.mailbox.is_playing());
        player.stop();
        assert!(player.mailbox.is_stopped());
        eprintln!("paused seek={}ms stopped=true", seek.position_ms);
    }
}
