//! FFmpeg PAM RGBA preview decoder, frame pacing and drop-oldest latest-frame slot.

use super::{SessionKind, with_session};
use crate::{Cancellation, ProcessingError};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::ffi::c_void;
use std::io::{BufReader, Read};
use std::os::windows::process::CommandExt;
use std::process::{Child, Command, ExitStatus, Stdio};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

const CREATE_NO_WINDOW: u32 = 0x0800_0000;
const CREATE_WAITABLE_TIMER_HIGH_RESOLUTION: u32 = 0x0000_0002;
const TIMER_ALL_ACCESS: u32 = 0x001F_0003;

#[link(name = "kernel32")]
unsafe extern "system" {
    fn CreateWaitableTimerExW(
        attributes: *mut c_void,
        name: *const u16,
        flags: u32,
        desired_access: u32,
    ) -> *mut c_void;
    fn SetWaitableTimer(
        timer: *mut c_void,
        due_time: *const i64,
        period: i32,
        completion: *mut c_void,
        argument: *mut c_void,
        resume: i32,
    ) -> i32;
    fn WaitForSingleObject(handle: *mut c_void, milliseconds: u32) -> u32;
    fn CloseHandle(object: *mut c_void) -> i32;
}

struct Pacer {
    timer: usize,
}

impl Pacer {
    fn new() -> Self {
        let mut timer = unsafe {
            CreateWaitableTimerExW(
                std::ptr::null_mut(),
                std::ptr::null(),
                CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
                TIMER_ALL_ACCESS,
            )
        };
        if timer.is_null() {
            timer = unsafe {
                CreateWaitableTimerExW(std::ptr::null_mut(), std::ptr::null(), 0, TIMER_ALL_ACCESS)
            };
        }
        Self {
            timer: timer as usize,
        }
    }

    fn wait(&self, milliseconds: f64, core: &VideoCore) -> bool {
        if milliseconds <= 0.0 {
            return true;
        }
        if self.timer == 0 {
            let deadline = Instant::now() + Duration::from_secs_f64(milliseconds / 1000.0);
            while Instant::now() < deadline {
                if core.closed.load(Ordering::SeqCst) {
                    return false;
                }
                let remaining = deadline.saturating_duration_since(Instant::now());
                if remaining.is_zero() {
                    break;
                }
                thread::sleep(remaining.min(Duration::from_millis(10)));
            }
            return !core.closed.load(Ordering::SeqCst);
        }
        let mut remaining = milliseconds;
        while remaining > 0.25 {
            if core.closed.load(Ordering::SeqCst) {
                return false;
            }
            let slice = remaining.min(10.0);
            let due_time = -((slice * 10_000.0).round() as i64);
            if due_time >= 0 {
                break;
            }
            let start = Instant::now();
            let set = unsafe {
                SetWaitableTimer(
                    self.timer as *mut c_void,
                    &due_time,
                    0,
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    0,
                )
            };
            if set == 0 {
                thread::sleep(Duration::from_secs_f64(slice / 1000.0));
            } else {
                let timeout = (slice.ceil() as u32) + 5;
                unsafe {
                    WaitForSingleObject(self.timer as *mut c_void, timeout);
                }
            }
            let elapsed = start.elapsed().as_secs_f64() * 1000.0;
            remaining -= elapsed;
        }
        !core.closed.load(Ordering::SeqCst)
    }
}

impl Drop for Pacer {
    fn drop(&mut self) {
        if self.timer != 0 {
            unsafe {
                CloseHandle(self.timer as *mut c_void);
            }
            self.timer = 0;
        }
    }
}

const MAX_RECYCLE_FRAMES: usize = 2;

struct Frame {
    data: Vec<u8>,
    width: usize,
    height: usize,
    position_ms: i64,
}

#[derive(Serialize, Clone, Default)]
#[serde(rename_all = "camelCase")]
pub(crate) struct VideoCounters {
    pub produced: u64,
    pub dropped_channel: u64,
    pub dropped_audio: u64,
    pub returned_write_failure: u64,
    pub returned_decode_abort: u64,
    pub returned_drain: u64,
}

struct VideoState {
    pending: Option<Arc<Frame>>,
    current: Option<Arc<Frame>>,
    recycle: Vec<Vec<u8>>,
    eof: bool,
    error: Option<String>,
    audio_clock: Option<i64>,
    counters: VideoCounters,
    last_width: usize,
    last_height: usize,
    frame_bytes: usize,
}

struct VideoCore {
    state: Mutex<VideoState>,
    cv: Condvar,
    closed: AtomicBool,
}

impl VideoCore {
    fn lock(&self) -> std::sync::MutexGuard<'_, VideoState> {
        self.state.lock().unwrap_or_else(|error| error.into_inner())
    }

    fn wait_until_taken(&self) {
        let _state = self
            .cv
            .wait_while(self.lock(), |state| {
                state.pending.is_some() && !self.closed.load(Ordering::SeqCst)
            })
            .unwrap_or_else(|error| error.into_inner());
    }
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct VideoCloseSummary {
    closed: bool,
    kind: &'static str,
    counters: VideoCounters,
    frame_bytes: usize,
    last_width: usize,
    last_height: usize,
}

pub(crate) struct VideoSession {
    core: Arc<VideoCore>,
    child: Arc<Mutex<Option<Child>>>,
    decoder: Option<JoinHandle<()>>,
    watchdog: Option<JoinHandle<()>>,
    watch_stop: Arc<AtomicBool>,
}

impl Drop for VideoSession {
    fn drop(&mut self) {
        if self.decoder.is_some() || self.watchdog.is_some() {
            self.shutdown();
        }
    }
}

impl VideoSession {
    pub fn notify(&self) {
        self.core.cv.notify_all();
    }

    pub fn shutdown(&mut self) {
        {
            // 与起播等待共用状态锁，避免取消发生在检查条件与进入等待之间。
            let _state = self.core.lock();
            self.core.closed.store(true, Ordering::SeqCst);
        }
        self.core.cv.notify_all();
        self.watch_stop.store(true, Ordering::SeqCst);
        if let Ok(mut slot) = self.child.lock() {
            if let Some(child) = slot.as_mut() {
                let _ = child.kill();
            }
        }
        if let Some(handle) = self.decoder.take() {
            let _ = handle.join();
        }
        if let Some(handle) = self.watchdog.take() {
            let _ = handle.join();
        }
        if let Ok(mut slot) = self.child.lock() {
            if let Some(mut child) = slot.take() {
                let _ = child.kill();
                let _ = child.wait();
            }
        }
        let (pending, current, recycled) = {
            let mut state = self.core.lock();
            let pending = state.pending.take();
            if pending.is_some() {
                state.counters.returned_drain += 1;
            }
            let current = state.current.take();
            let recycled = std::mem::take(&mut state.recycle);
            (pending, current, recycled)
        };
        drop(pending);
        drop(current);
        drop(recycled);
    }

    pub fn snapshot(&self) -> VideoCloseSummary {
        let state = self.core.lock();
        VideoCloseSummary {
            closed: true,
            kind: "video",
            counters: state.counters.clone(),
            frame_bytes: state.frame_bytes,
            last_width: state.last_width,
            last_height: state.last_height,
        }
    }

    #[cfg(test)]
    pub(crate) fn clear_current(&mut self) {
        let old = self.core.lock().current.take();
        drop(old);
    }

    pub fn copy_frame(&self, destination: *mut u8, byte_length: usize) -> i32 {
        let frame = {
            let state = self.core.lock();
            match state.current.as_ref() {
                Some(frame) => Arc::clone(frame),
                None => return -3,
            }
        };
        if frame.data.len() != byte_length {
            return -1;
        }
        unsafe {
            std::ptr::copy_nonoverlapping(frame.data.as_ptr(), destination, byte_length);
        }
        0
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct OpenRequest {
    ffmpeg: String,
    path: String,
    #[serde(default)]
    position_ms: i64,
    preview_width: usize,
    preview_height: usize,
    preview_fps: f64,
    #[serde(default)]
    initial_audio_clock_ms: Option<i64>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct OpenResponse {
    session_id: u64,
}

fn parse_request<T: for<'de> Deserialize<'de>>(payload: Value) -> Result<T, ProcessingError> {
    serde_json::from_value(payload)
        .map_err(|error| ProcessingError::Failure(format!("播放器请求无效：{error}")))
}

fn normalize_fps(fps: f64) -> f64 {
    if fps.is_finite() && fps > 0.0 {
        fps.clamp(1.0, 240.0)
    } else {
        24.0
    }
}

pub(crate) fn open(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    cancel.check()?;
    let mut request: OpenRequest = parse_request(payload)?;
    request.preview_width = request.preview_width.max(2);
    request.preview_height = request.preview_height.max(2);
    request.preview_fps = normalize_fps(request.preview_fps);
    let core = Arc::new(VideoCore {
        state: Mutex::new(VideoState {
            pending: None,
            current: None,
            recycle: Vec::new(),
            eof: false,
            error: None,
            audio_clock: request.initial_audio_clock_ms,
            counters: VideoCounters::default(),
            last_width: request.preview_width,
            last_height: request.preview_height,
            frame_bytes: 0,
        }),
        cv: Condvar::new(),
        closed: AtomicBool::new(false),
    });
    let child = Arc::new(Mutex::new(None));
    let watch_stop = Arc::new(AtomicBool::new(false));
    let deadline = Arc::new(Mutex::new(None::<Instant>));
    let deadline_cv = Arc::new(Condvar::new());
    let timed_out = Arc::new(AtomicBool::new(false));

    let core_for_decoder = Arc::clone(&core);
    let child_for_decoder = Arc::clone(&child);
    let deadline_for_decoder = Arc::clone(&deadline);
    let timed_out_for_decoder = Arc::clone(&timed_out);
    let req_for_decoder = OpenRequest {
        ffmpeg: request.ffmpeg.clone(),
        path: request.path.clone(),
        position_ms: request.position_ms,
        preview_width: request.preview_width,
        preview_height: request.preview_height,
        preview_fps: request.preview_fps,
        initial_audio_clock_ms: request.initial_audio_clock_ms,
    };
    let decoder = thread::Builder::new()
        .name("player-video-decode".into())
        .spawn(move || {
            decode_main(
                req_for_decoder,
                core_for_decoder,
                child_for_decoder,
                deadline_for_decoder,
                timed_out_for_decoder,
            );
        })
        .map_err(|error| ProcessingError::Failure(format!("启动视频解码线程失败：{error}")))?;

    let child_for_watchdog = Arc::clone(&child);
    let deadline_for_watchdog = Arc::clone(&deadline);
    let deadline_cv_for_watchdog = Arc::clone(&deadline_cv);
    let timed_out_for_watchdog = Arc::clone(&timed_out);
    let stop_for_watchdog = Arc::clone(&watch_stop);
    // 创建看门狗或注册失败时由会话回收已启动的解码线程和外部进程。
    let mut session = VideoSession {
        core,
        child,
        decoder: Some(decoder),
        watchdog: None,
        watch_stop,
    };
    let watchdog = thread::Builder::new()
        .name("player-video-timeout".into())
        .spawn(move || {
            loop {
                if stop_for_watchdog.load(Ordering::SeqCst) {
                    break;
                }
                let guard = deadline_for_watchdog
                    .lock()
                    .unwrap_or_else(|error| error.into_inner());
                if let Some(limit) = *guard {
                    if Instant::now() >= limit && !timed_out_for_watchdog.swap(true, Ordering::SeqCst) {
                        drop(guard);
                        if let Ok(mut slot) = child_for_watchdog.lock() {
                            if let Some(child) = slot.as_mut() {
                                let _ = child.kill();
                            }
                        }
                        continue;
                    }
                }
                let _ = deadline_cv_for_watchdog
                    .wait_timeout(guard, Duration::from_millis(10));
            }
        })
        .map_err(|error| ProcessingError::Failure(format!("启动视频超时监视线程失败：{error}")))?;

    session.watchdog = Some(watchdog);
    let session_id = super::register(SessionKind::Video(Mutex::new(session)))?;
    Ok(serde_json::to_value(OpenResponse { session_id })
        .map_err(|error| ProcessingError::Failure(error.to_string()))?)
}

fn pix_fmt_seconds(position_ms: i64) -> String {
    format!("{:.3}", position_ms as f64 / 1000.0)
}

fn trim_decimal(value: &str) -> String {
    let mut text = value.to_owned();
    while text.contains('.') && text.ends_with('0') {
        text.pop();
    }
    if text.ends_with('.') {
        text.pop();
    }
    text
}

fn build_args(request: &OpenRequest) -> Vec<String> {
    let fps_text = trim_decimal(&format!("{:.3}", request.preview_fps));
    let scale = format!(
        "fps={fps_text},scale='min({},iw)':'min({},ih)':force_original_aspect_ratio=decrease:force_divisible_by=2:flags=lanczos",
        request.preview_width, request.preview_height
    );
    vec![
        "-nostdin".into(),
        "-hide_banner".into(),
        "-loglevel".into(),
        "error".into(),
        "-err_detect".into(),
        "ignore_err".into(),
        "-fflags".into(),
        "+discardcorrupt+genpts".into(),
        "-ss".into(),
        pix_fmt_seconds(request.position_ms),
        "-i".into(),
        request.path.clone(),
        "-map".into(),
        "0:V:0".into(),
        "-an".into(),
        "-sn".into(),
        "-dn".into(),
        "-vf".into(),
        scale,
        "-threads".into(),
        "0".into(),
        "-pix_fmt".into(),
        "rgba".into(),
        "-c:v".into(),
        "pam".into(),
        "-f".into(),
        "image2pipe".into(),
        "pipe:1".into(),
    ]
}

#[cfg(test)]
fn read_frame<R: Read>(
    reader: &mut BufReader<R>,
    preview_width: usize,
    preview_height: usize,
) -> Result<Option<(Vec<u8>, usize, usize)>, String> {
    let mut rgba = Vec::new();
    match read_frame_into(reader, preview_width, preview_height, &mut rgba)? {
        Some((width, height)) => Ok(Some((rgba, width, height))),
        None => Ok(None),
    }
}

fn read_frame_into<R: Read>(
    reader: &mut BufReader<R>,
    preview_width: usize,
    preview_height: usize,
    rgba: &mut Vec<u8>,
) -> Result<Option<(usize, usize)>, String> {
    let mut header = [0u8; 256];
    let mut length = 0usize;
    loop {
        let mut byte = [0u8; 1];
        match reader.read(&mut byte) {
            Ok(0) => {
                if length == 0 {
                    return Ok(None);
                }
                return Err("视频帧头不完整。".into());
            }
            Ok(_) => {
                header[length] = byte[0];
                length += 1;
                if byte[0] == b'\n' && header[..length].ends_with(b"ENDHDR\n") {
                    break;
                }
                if length == header.len() {
                    break;
                }
            }
            Err(error) => return Err(format!("读取视频帧失败：{error}")),
        }
    }
    let text = std::str::from_utf8(&header[..length])
        .map_err(|_| "FFmpeg 返回的视频帧格式无效。".to_owned())?;
    let fields: Vec<&str> = text.split('\n').collect();
    if fields.len() < 7
        || fields[0] != "P7"
        || !fields[1].starts_with("WIDTH ")
        || !fields[2].starts_with("HEIGHT ")
        || fields[3] != "DEPTH 4"
        || fields[4] != "MAXVAL 255"
    {
        return Err("FFmpeg 返回的视频帧格式无效。".into());
    }
    let width: usize = fields[1][6..]
        .parse()
        .map_err(|_| "FFmpeg 返回的视频帧格式无效。".to_owned())?;
    let height: usize = fields[2][7..]
        .parse()
        .map_err(|_| "FFmpeg 返回的视频帧格式无效。".to_owned())?;
    if width < 1 || height < 1 || width > preview_width || height > preview_height {
        return Err("FFmpeg 返回的视频帧格式无效。".into());
    }
    let byte_length = width
        .checked_mul(height)
        .and_then(|value| value.checked_mul(4))
        .ok_or_else(|| "FFmpeg 返回的视频帧格式无效。".to_owned())?;
    // 分辨率可在流内变化。同尺寸直接复用，只初始化增长部分。
    rgba.resize(byte_length, 0);
    const CHUNK_BYTES: usize = 1024 * 1024;
    for chunk in rgba.chunks_mut(CHUNK_BYTES) {
        reader
            .read_exact(chunk)
            .map_err(|error| format!("读取视频帧失败：{error}"))?;
    }
    Ok(Some((width, height)))
}

fn reap_child(
    slot: &Arc<Mutex<Option<Child>>>,
    kill_first: bool,
    timeout: Duration,
) -> Option<ExitStatus> {
    if kill_first {
        if let Ok(mut guard) = slot.lock() {
            if let Some(child) = guard.as_mut() {
                let _ = child.kill();
            }
        }
    }
    let start = Instant::now();
    loop {
        let state = {
            if let Ok(mut guard) = slot.lock() {
                if let Some(child) = guard.as_mut() {
                    match child.try_wait() {
                        Ok(Some(status)) => Some(Some(status)),
                        Ok(None) => None,
                        Err(_) => Some(None),
                    }
                } else {
                    Some(None)
                }
            } else {
                Some(None)
            }
        };
        if let Some(status) = state {
            if let Ok(mut guard) = slot.lock() {
                let _ = guard.take();
            }
            return status;
        }
        if start.elapsed() >= timeout {
            if let Ok(mut guard) = slot.lock() {
                if let Some(child) = guard.as_mut() {
                    let _ = child.kill();
                }
            }
            // Reap after kill without another long wait.
            loop {
                let done = {
                    if let Ok(mut guard) = slot.lock() {
                        if let Some(child) = guard.as_mut() {
                            match child.try_wait() {
                                Ok(Some(status)) => Some(Some(status)),
                                Ok(None) => None,
                                Err(_) => Some(None),
                            }
                        } else {
                            Some(None)
                        }
                    } else {
                        Some(None)
                    }
                };
                if let Some(status) = done {
                    if let Ok(mut guard) = slot.lock() {
                        let _ = guard.take();
                    }
                    return status;
                }
                thread::sleep(Duration::from_millis(2));
            }
        }
        thread::sleep(Duration::from_millis(3));
    }
}

fn tail_chars(text: &str, max: usize) -> String {
    let count = text.chars().count();
    if count <= max {
        text.to_owned()
    } else {
        text.chars().skip(count - max).collect()
    }
}

fn take_recycled(core: &VideoCore) -> Vec<u8> {
    core.lock().recycle.pop().unwrap_or_default()
}

fn recycle_data(core: &VideoCore, data: Vec<u8>) {
    if data.is_empty() {
        return;
    }
    let mut state = core.lock();
    if state.recycle.len() < MAX_RECYCLE_FRAMES {
        state.recycle.push(data);
    }
}

fn recycle_frame(core: &VideoCore, frame: Arc<Frame>) {
    if let Ok(frame) = Arc::try_unwrap(frame) {
        recycle_data(core, frame.data);
    }
}

fn decode_main(
    request: OpenRequest,
    core: Arc<VideoCore>,
    child_slot: Arc<Mutex<Option<Child>>>,
    deadline: Arc<Mutex<Option<Instant>>>,
    timed_out: Arc<AtomicBool>,
) {
    let fail_only = |message: String| {
        if core.closed.load(Ordering::SeqCst) {
            return;
        }
        let mut state = core.lock();
        state.error = Some(message);
        drop(state);
        core.cv.notify_all();
    };
    let args = build_args(&request);
    let mut command = Command::new(&request.ffmpeg);
    command
        .args(&args)
        .creation_flags(CREATE_NO_WINDOW)
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped());
    let mut child = match command.spawn() {
        Ok(child) => child,
        Err(_) => {
            fail_only("无法启动 FFmpeg。".into());
            return;
        }
    };
    let stdout = match child.stdout.take() {
        Some(value) => value,
        None => {
            fail_only("无法启动 FFmpeg。".into());
            return;
        }
    };
    let stderr = child.stderr.take();
    if let Ok(mut slot) = child_slot.lock() {
        *slot = Some(child);
    }
    let stderr_buffer = Arc::new(Mutex::new(Vec::<u8>::new()));
    let stderr_thread = stderr.map(|mut stderr| {
        let buffer = Arc::clone(&stderr_buffer);
        thread::spawn(move || {
            let mut chunk = [0u8; 8192];
            loop {
                match stderr.read(&mut chunk) {
                    Ok(0) | Err(_) => break,
                    Ok(count) => {
                        if let Ok(mut guard) = buffer.lock() {
                            guard.extend_from_slice(&chunk[..count]);
                        }
                    }
                }
            }
        })
    });
    let mut output = BufReader::with_capacity(65536, stdout);
    let pacer = Pacer::new();
    let mut clock: Option<Instant> = None;
    let mut index: i64 = 0;
    let mut natural_eof = false;
    let mut fatal: Option<String> = None;
    let mut timed_out_during_read = false;

    loop {
        if core.closed.load(Ordering::SeqCst) {
            break;
        }
        // Arm watchdog before each frame read.
        {
            let mut guard = deadline.lock().unwrap_or_else(|error| error.into_inner());
            *guard = Some(Instant::now() + Duration::from_secs(15));
        }
        let offset = (index as f64 * 1000.0 / request.preview_fps).round_ties_even() as i64;
        let target_position = request.position_ms + offset;
        let mut reused = take_recycled(&core);
        let frame_result = read_frame_into(
            &mut output,
            request.preview_width,
            request.preview_height,
            &mut reused,
        );
        {
            let mut guard = deadline.lock().unwrap_or_else(|error| error.into_inner());
            *guard = None;
        }
        match frame_result {
            Ok(Some((width, height))) => {
                let data = reused;
                if core.closed.load(Ordering::SeqCst) {
                    {
                        let mut state = core.lock();
                        state.counters.produced += 1;
                        state.counters.returned_decode_abort += 1;
                        state.last_width = width;
                        state.last_height = height;
                        state.frame_bytes = data.len();
                    }
                    recycle_data(&core, data);
                    break;
                }
                if timed_out.load(Ordering::SeqCst) {
                    timed_out_during_read = true;
                    {
                        let mut state = core.lock();
                        state.counters.produced += 1;
                        state.counters.returned_decode_abort += 1;
                        state.last_width = width;
                        state.last_height = height;
                        state.frame_bytes = data.len();
                    }
                    recycle_data(&core, data);
                    break;
                }
                {
                    let mut state = core.lock();
                    state.counters.produced += 1;
                    state.last_width = width;
                    state.last_height = height;
                    state.frame_bytes = data.len();
                }
                let epoch = *clock.get_or_insert_with(Instant::now);
                let audio_position = core.lock().audio_clock;
                let wait_ms = if let Some(audio) = audio_position {
                    (target_position - audio) as f64
                } else {
                    offset as f64 - epoch.elapsed().as_secs_f64() * 1000.0
                };
                if wait_ms >= 0.5 && !pacer.wait(wait_ms.min(250.0), &core) {
                    {
                        let mut state = core.lock();
                        state.counters.returned_decode_abort += 1;
                    }
                    recycle_data(&core, data);
                    break;
                }
                if audio_position.is_some() && wait_ms < -80.0 && index > 0 {
                    {
                        let mut state = core.lock();
                        state.counters.dropped_audio += 1;
                    }
                    recycle_data(&core, data);
                    index += 1;
                    continue;
                }
                let recycled_old = {
                    let mut state = core.lock();
                    // 短调度抖动时先持有已解码帧，最多等到下一帧的绝对截止点。
                    // 持续过载仍丢旧帧，音频追赶不增加等待，也不改变稳态时钟。
                    if state.pending.is_some() && state.audio_clock.is_none() {
                        let next_due =
                            Duration::from_secs_f64((index + 1) as f64 / request.preview_fps);
                        let budget = next_due.saturating_sub(epoch.elapsed());
                        (state, _) = core
                            .cv
                            .wait_timeout_while(state, budget, |s| {
                                s.pending.is_some()
                                    && s.audio_clock.is_none()
                                    && !core.closed.load(Ordering::SeqCst)
                            })
                            .unwrap_or_else(|error| error.into_inner());
                    }
                    if core.closed.load(Ordering::SeqCst) {
                        state.counters.returned_decode_abort += 1;
                        drop(state);
                        recycle_data(&core, data);
                        break;
                    }
                    let old = state.pending.replace(Arc::new(Frame {
                        data,
                        width,
                        height,
                        position_ms: target_position,
                    }));
                    if old.is_some() {
                        state.counters.dropped_channel += 1;
                    }
                    old
                };
                if let Some(old) = recycled_old {
                    recycle_frame(&core, old);
                }
                core.cv.notify_all();
                // 首帧被取走后可预解下一帧，但首次渲染未结束时不能覆盖它。
                // 第二次取帧才确定连续播放的墙钟原点；外部音频时钟仍优先。
                if index <= 1 && audio_position.is_none() {
                    core.wait_until_taken();
                    clock = Some(Instant::now() - Duration::from_millis(offset as u64));
                }
                index += 1;
            }
            Ok(None) => {
                recycle_data(&core, reused);
                natural_eof = true;
                break;
            }
            Err(message) => {
                recycle_data(&core, reused);
                if core.closed.load(Ordering::SeqCst) {
                    break;
                }
                if timed_out.load(Ordering::SeqCst) {
                    timed_out_during_read = true;
                } else {
                    fatal = Some(message);
                }
                break;
            }
        }
    }

    // Watchdog is no longer needed once decoding stops.
    {
        let mut guard = deadline.lock().unwrap_or_else(|error| error.into_inner());
        *guard = None;
    }

    let mut status: Option<ExitStatus> = None;
    if natural_eof && !core.closed.load(Ordering::SeqCst) && !timed_out.load(Ordering::SeqCst) && fatal.is_none() {
        // Wait for FFmpeg exit under the same 15-second timeout budget.
        {
            let mut guard = deadline.lock().unwrap_or_else(|error| error.into_inner());
            *guard = Some(Instant::now() + Duration::from_secs(15));
        }
        let start = Instant::now();
        loop {
            if core.closed.load(Ordering::SeqCst) || timed_out.load(Ordering::SeqCst) {
                break;
            }
            let exited = {
                if let Ok(mut guard) = child_slot.lock() {
                    if let Some(child) = guard.as_mut() {
                        match child.try_wait() {
                            Ok(Some(value)) => Some(Some(value)),
                            Ok(None) => None,
                            Err(_) => Some(None),
                        }
                    } else {
                        Some(None)
                    }
                } else {
                    Some(None)
                }
            };
            if let Some(value) = exited {
                status = value;
                break;
            }
            if start.elapsed() >= Duration::from_secs(15) {
                timed_out.store(true, Ordering::SeqCst);
                break;
            }
            thread::sleep(Duration::from_millis(3));
        }
        {
            let mut guard = deadline.lock().unwrap_or_else(|error| error.into_inner());
            *guard = None;
        }
    }

    let needs_kill = core.closed.load(Ordering::SeqCst)
        || !natural_eof
        || timed_out.load(Ordering::SeqCst)
        || fatal.is_some();
    if status.is_none() {
        status = reap_child(&child_slot, needs_kill, Duration::from_secs(2));
    } else if needs_kill {
        if let Ok(mut guard) = child_slot.lock() {
            if let Some(child) = guard.as_mut() {
                let _ = child.kill();
            }
            let _ = guard.take();
        }
    } else {
        if let Ok(mut guard) = child_slot.lock() {
            let _ = guard.take();
        }
    }
    drop(output);
    if let Some(handle) = stderr_thread {
        let _ = handle.join();
    }
    if core.closed.load(Ordering::SeqCst) {
        return;
    }
    let stderr_text = stderr_buffer
        .lock()
        .map(|guard| String::from_utf8_lossy(&guard).into_owned())
        .unwrap_or_default();
    let mut final_error = fatal;
    if timed_out.load(Ordering::SeqCst) || timed_out_during_read {
        final_error = Some("FFmpeg 读取视频帧超时。".into());
    }
    if final_error.is_none() {
        let success = status.map(|value| value.success()).unwrap_or(false);
        if !natural_eof || index == 0 || !success {
            final_error = Some(format!("FFmpeg 未能连续解码视频。{}", tail_chars(&stderr_text, 400)));
        }
    }
    let mut state = core.lock();
    if let Some(error) = final_error {
        state.error = Some(error);
    } else {
        state.eof = true;
    }
    drop(state);
    core.cv.notify_all();
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SessionRequest {
    session_id: u64,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct NextResponse {
    status: &'static str,
    error: Option<String>,
    width: usize,
    height: usize,
    position_ms: i64,
    frame_bytes: usize,
    last_width: usize,
    last_height: usize,
    counters: VideoCounters,
}

fn snapshot_response(
    status: &'static str,
    error: Option<String>,
    width: usize,
    height: usize,
    position_ms: i64,
    state: &VideoState,
) -> NextResponse {
    NextResponse {
        status,
        error,
        width,
        height,
        position_ms,
        frame_bytes: state.frame_bytes,
        last_width: state.last_width,
        last_height: state.last_height,
        counters: state.counters.clone(),
    }
}

pub(crate) fn next(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    cancel.check()?;
    let request: SessionRequest = parse_request(payload)?;
    let session_id = request.session_id;
    let session = super::acquire(session_id)?;
    let core = {
        let SessionKind::Video(lock) = &session.kind else {
            return Err(ProcessingError::Failure("播放会话类型不匹配。".into()));
        };
        let guard = lock
            .lock()
            .map_err(|_| ProcessingError::Failure("视频会话状态损坏。".into()))?;
        Arc::clone(&guard.core)
    };
    let mut state = core.lock();
    loop {
        if let Some(frame) = state.pending.take() {
            let width = frame.width;
            let height = frame.height;
            let position_ms = frame.position_ms;
            let old = state.current.replace(frame);
            let response = snapshot_response("frame", None, width, height, position_ms, &state);
            drop(state);
            core.cv.notify_all();
            if let Some(old) = old {
                recycle_frame(&core, old);
            }
            return serde_json::to_value(response)
                .map_err(|error| ProcessingError::Failure(error.to_string()));
        }
        if let Some(error) = state.error.clone() {
            let response = snapshot_response("error", Some(error), 0, 0, 0, &state);
            drop(state);
            return serde_json::to_value(response)
                .map_err(|error| ProcessingError::Failure(error.to_string()));
        }
        if state.eof {
            let response = snapshot_response("eof", None, 0, 0, 0, &state);
            drop(state);
            return serde_json::to_value(response)
                .map_err(|error| ProcessingError::Failure(error.to_string()));
        }
        if session.is_closed() || core.closed.load(Ordering::SeqCst) {
            return Err(ProcessingError::Failure("播放会话已关闭。".into()));
        }
        cancel.check()?;
        let (guard, _) = core
            .cv
            .wait_timeout(state, Duration::from_millis(5))
            .map_err(|_| ProcessingError::Failure("视频会话状态损坏。".into()))?;
        state = guard;
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct AudioClockRequest {
    session_id: u64,
    #[serde(default)]
    position_ms: Option<i64>,
}

pub(crate) fn audio_clock(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    cancel.check()?;
    let request: AudioClockRequest = parse_request(payload)?;
    with_session(request.session_id, |session| {
        let SessionKind::Video(lock) = &session.kind else {
            return Err(ProcessingError::Failure("播放会话类型不匹配。".into()));
        };
        let guard = lock
            .lock()
            .map_err(|_| ProcessingError::Failure("视频会话状态损坏。".into()))?;
        let mut state = guard.core.lock();
        if state.audio_clock.is_none() && request.position_ms.is_some() {
            guard.core.cv.notify_all();
        }
        state.audio_clock = request.position_ms;
        Ok(Value::Null)
    })
}


#[cfg(test)]
pub(crate) fn test_session(data: Vec<u8>, width: usize, height: usize) -> VideoSession {
    let frame_bytes = data.len();
    let core = Arc::new(VideoCore {
        state: Mutex::new(VideoState {
            pending: None,
            current: Some(Arc::new(Frame {
                data,
                width,
                height,
                position_ms: 123,
            })),
            recycle: Vec::new(),
            eof: false,
            error: None,
            audio_clock: None,
            counters: VideoCounters {
                produced: 1,
                ..VideoCounters::default()
            },
            last_width: width,
            last_height: height,
            frame_bytes,
        }),
        cv: Condvar::new(),
        closed: AtomicBool::new(false),
    });
    VideoSession {
        core,
        child: Arc::new(Mutex::new(None)),
        decoder: None,
        watchdog: None,
        watch_stop: Arc::new(AtomicBool::new(false)),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Cursor;

    fn pam_frame(width: usize, height: usize, fill: u8) -> Vec<u8> {
        let mut data = format!(
            "P7
WIDTH {width}
HEIGHT {height}
DEPTH 4
MAXVAL 255
TUPLTYPE RGB_ALPHA
ENDHDR
"
        )
        .into_bytes();
        data.extend(std::iter::repeat_n(fill, width * height * 4));
        data
    }

    #[test]
    fn read_frame_parses_pam_and_reads_in_chunks() {
        let width = 1024usize;
        let height = 513usize;
        let mut stream = pam_frame(width, height, 7);
        stream.extend_from_slice(&pam_frame(2, 2, 9));
        let mut reader = BufReader::with_capacity(65536, Cursor::new(stream));
        let first = read_frame(&mut reader, 1024, 1024).unwrap().unwrap();
        assert_eq!((first.1, first.2), (width, height));
        assert_eq!(first.0.len(), width * height * 4);
        assert!(first.0.iter().all(|value| *value == 7));
        let second = read_frame(&mut reader, 1024, 1024).unwrap().unwrap();
        assert_eq!((second.1, second.2), (2, 2));
        assert!(second.0.iter().all(|value| *value == 9));
        assert!(read_frame(&mut reader, 1024, 1024).unwrap().is_none());
    }

    #[test]
    fn recycled_frame_handles_size_changes_and_short_reads() {
        let mut stream = pam_frame(3, 2, 1);
        stream.extend(pam_frame(4, 2, 2));
        stream.extend(pam_frame(2, 1, 3));
        stream.extend(pam_frame(4, 2, 4));
        stream.pop();
        let mut reader = BufReader::new(Cursor::new(stream));
        let mut rgba = Vec::new();
        for (width, height, value) in [(3, 2, 1), (4, 2, 2), (2, 1, 3)] {
            let size = read_frame_into(&mut reader, 4, 2, &mut rgba).unwrap();
            assert_eq!(size, Some((width, height)));
            assert_eq!(rgba, vec![value; width * height * 4]);
        }
        assert!(read_frame_into(&mut reader, 4, 2, &mut rgba).is_err());
    }

    #[test]
    fn read_frame_rejects_bad_header_and_oversize() {
        let mut bad = BufReader::with_capacity(
            16,
            Cursor::new(b"P7
WIDTH 2
HEIGHT 2
DEPTH 3
MAXVAL 255
ENDHDR
".to_vec()),
        );
        assert_eq!(
            read_frame(&mut bad, 900, 900).unwrap_err(),
            "FFmpeg 返回的视频帧格式无效。"
        );
        let mut over =
            BufReader::with_capacity(16, Cursor::new(pam_frame(4, 2, 1)));
        assert_eq!(
            read_frame(&mut over, 3, 900).unwrap_err(),
            "FFmpeg 返回的视频帧格式无效。"
        );
    }

    #[test]
    fn normalize_fps_clamps() {
        assert_eq!(normalize_fps(0.0), 24.0);
        assert_eq!(normalize_fps(f64::NAN), 24.0);
        assert_eq!(normalize_fps(10_000.0), 240.0);
        assert_eq!(normalize_fps(25.0), 25.0);
    }
}
