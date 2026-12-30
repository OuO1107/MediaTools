//! WinMM waveOut audio preview host: FFmpeg s16le 48k stereo PCM -> waveOut.

use super::{SessionKind, with_session};
use crate::{Cancellation, ProcessingError};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::collections::VecDeque;
use std::ffi::c_void;
use std::io::Read;
use std::os::windows::process::CommandExt;
use std::process::{Child, ChildStdout, Command, Stdio};
use std::sync::atomic::{AtomicBool, AtomicI64, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

const CREATE_NO_WINDOW: u32 = 0x0800_0000;
const SAMPLE_RATE: u32 = 48_000;
const CHANNELS: u16 = 2;
const BITS_PER_SAMPLE: u16 = 16;
const BLOCK_ALIGN: usize = 4;
const BYTES_PER_SECOND: i64 = 192_000;
const BUFFER_COUNT: usize = 8;
const BUFFER_BYTES: usize = 9_600;
const CALLBACK_EVENT: u32 = 0x0005_0000;
const WHDR_DONE: u32 = 0x0000_0001;
const WHDR_PREPARED: u32 = 0x0000_0002;
const TIME_BYTES: u32 = 0x0000_0004;
const WAVE_MAPPER: u32 = u32::MAX;
const MMSYSERR_NOERROR: i32 = 0;

#[link(name = "kernel32")]
unsafe extern "system" {
    fn CreateEventW(
        attributes: *mut c_void,
        manual_reset: i32,
        initial_state: i32,
        name: *const u16,
    ) -> *mut c_void;
    fn SetEvent(event: *mut c_void) -> i32;
    fn CloseHandle(object: *mut c_void) -> i32;
    fn WaitForSingleObject(handle: *mut c_void, milliseconds: u32) -> u32;
}

#[repr(C)]
struct WaveFormatEx {
    format_tag: u16,
    channels: u16,
    samples_per_sec: u32,
    avg_bytes_per_sec: u32,
    block_align: u16,
    bits_per_sample: u16,
    cb_size: u16,
}

#[repr(C)]
#[derive(Clone, Copy)]
struct WaveHdr {
    lp_data: *mut u8,
    buffer_length: u32,
    bytes_recorded: u32,
    user: usize,
    flags: u32,
    loops: u32,
    next: *mut WaveHdr,
    reserved: usize,
}

impl Default for WaveHdr {
    fn default() -> Self {
        Self {
            lp_data: std::ptr::null_mut(),
            buffer_length: 0,
            bytes_recorded: 0,
            user: 0,
            flags: 0,
            loops: 0,
            next: std::ptr::null_mut(),
            reserved: 0,
        }
    }
}

#[repr(C)]
struct MmTime {
    w_type: u32,
    u_cb: u32,
    u_pad: u32,
}

#[link(name = "winmm")]
unsafe extern "system" {
    fn waveOutOpen(
        device: *mut usize,
        device_id: u32,
        format: *const WaveFormatEx,
        callback: usize,
        instance: usize,
        flags: u32,
    ) -> i32;
    fn waveOutPrepareHeader(device: usize, header: *mut WaveHdr, size: u32) -> i32;
    fn waveOutUnprepareHeader(device: usize, header: *mut WaveHdr, size: u32) -> i32;
    fn waveOutWrite(device: usize, header: *mut WaveHdr, size: u32) -> i32;
    fn waveOutReset(device: usize) -> i32;
    fn waveOutClose(device: usize) -> i32;
    fn waveOutGetPosition(device: usize, time: *mut MmTime, size: u32) -> i32;
}

struct AudioShared {
    logs: Mutex<VecDeque<String>>,
    active: AtomicBool,
    failed: AtomicBool,
    cancelled: AtomicBool,
    queued_bytes: AtomicI64,
    last_hardware_bytes: Mutex<i64>,
    has_hardware_clock: AtomicBool,
    wave_out: AtomicUsize,
    done_event: AtomicUsize,
}

impl AudioShared {
    fn log(&self, text: impl Into<String>) {
        if let Ok(mut guard) = self.logs.lock() {
            guard.push_back(text.into());
        }
    }

    fn position_ms(&self, start_ms: i64) -> Option<i64> {
        if !self.active.load(Ordering::SeqCst)
            || self.failed.load(Ordering::SeqCst)
            || self.cancelled.load(Ordering::SeqCst)
        {
            return None;
        }
        let wave_out = self.wave_out.load(Ordering::SeqCst);
        if wave_out == 0 {
            return None;
        }
        let mut hardware = self
            .last_hardware_bytes
            .lock()
            .unwrap_or_else(|error| error.into_inner());
        let mut time = MmTime {
            w_type: TIME_BYTES,
            u_cb: 0,
            u_pad: 0,
        };
        let rc = unsafe {
            waveOutGetPosition(wave_out, &mut time, size_of::<MmTime>() as u32)
        };
        if rc == MMSYSERR_NOERROR && time.w_type == TIME_BYTES {
            let hw_bytes = time.u_cb as i64;
            if hw_bytes > 0 {
                self.has_hardware_clock.store(true, Ordering::SeqCst);
                if hw_bytes > *hardware {
                    *hardware = hw_bytes;
                }
            }
        }
        if self.has_hardware_clock.load(Ordering::SeqCst) {
            Some(start_ms + (*hardware * 1000) / BYTES_PER_SECOND)
        } else {
            None
        }
    }
}

pub(crate) struct AudioSession {
    shared: Arc<AudioShared>,
    child: Arc<Mutex<Option<Child>>>,
    pump: Option<JoinHandle<()>>,
    done_event: usize,
    start_ms: i64,
}

impl Drop for AudioSession {
    fn drop(&mut self) {
        if self.done_event != 0 {
            self.shutdown();
        }
    }
}

impl AudioSession {
    pub fn wake(&self) {
        self.shared.cancelled.store(true, Ordering::SeqCst);
        let event = self.shared.done_event.load(Ordering::SeqCst);
        if event != 0 {
            unsafe {
                SetEvent(event as *mut c_void);
            }
        }
        let wave_out = self.shared.wave_out.load(Ordering::SeqCst);
        if wave_out != 0 {
            unsafe {
                waveOutReset(wave_out);
            }
        }
        if let Ok(mut slot) = self.child.lock() {
            if let Some(child) = slot.as_mut() {
                let _ = child.kill();
            }
        }
    }

    pub fn shutdown(&mut self) {
        self.wake();
        if let Some(handle) = self.pump.take() {
            let _ = handle.join();
        }
        if let Ok(mut slot) = self.child.lock() {
            if let Some(mut child) = slot.take() {
                let _ = child.kill();
                let _ = child.wait();
            }
        }
        if self.done_event != 0 {
            unsafe {
                CloseHandle(self.done_event as *mut c_void);
            }
            self.done_event = 0;
            self.shared.done_event.store(0, Ordering::SeqCst);
        }
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct StartRequest {
    ffmpeg: String,
    path: String,
    #[serde(default)]
    start_position_ms: i64,
    #[serde(default = "default_device")]
    device_id: u32,
}

fn default_device() -> u32 {
    WAVE_MAPPER
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct StartResponse {
    session_id: u64,
}

fn parse_request<T: for<'de> Deserialize<'de>>(payload: Value) -> Result<T, ProcessingError> {
    serde_json::from_value(payload)
        .map_err(|error| ProcessingError::Failure(format!("播放器请求无效：{error}")))
}

fn format_seconds(milliseconds: i64) -> String {
    format!("{:.3}", milliseconds.max(0) as f64 / 1000.0)
}

fn build_args(request: &StartRequest, start_ms: i64) -> Vec<String> {
    let mut args: Vec<String> = vec![
        "-nostdin".into(),
        "-hide_banner".into(),
        "-loglevel".into(),
        "error".into(),
        "-err_detect".into(),
        "ignore_err".into(),
        "-fflags".into(),
        "+discardcorrupt+genpts".into(),
    ];
    if start_ms > 0 {
        args.push("-ss".into());
        args.push(format_seconds(start_ms));
    }
    args.extend([
        "-i".into(),
        request.path.clone(),
        "-map".into(),
        "0:a:0?".into(),
        "-vn".into(),
        "-sn".into(),
        "-dn".into(),
        "-ac".into(),
        CHANNELS.to_string(),
        "-ar".into(),
        SAMPLE_RATE.to_string(),
        "-f".into(),
        "s16le".into(),
        "pipe:1".into(),
    ]);
    args
}

pub(crate) fn start(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    cancel.check()?;
    let request: StartRequest = parse_request(payload)?;
    let start_ms = request.start_position_ms.max(0);
    let args = build_args(&request, start_ms);
    let mut command = Command::new(&request.ffmpeg);
    command
        .args(&args)
        .creation_flags(CREATE_NO_WINDOW)
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped());
    let mut child = command
        .spawn()
        .map_err(|error| ProcessingError::Failure(format!("无法启动音频解码 FFmpeg：{error}")))?;
    let stdout = child
        .stdout
        .take()
        .ok_or_else(|| ProcessingError::Failure("无法启动音频解码 FFmpeg。".into()))?;
    let stderr = child.stderr.take();
    let done_event = unsafe { CreateEventW(std::ptr::null_mut(), 0, 0, std::ptr::null()) };
    if done_event.is_null() {
        let _ = child.kill();
        let _ = child.wait();
        return Err(ProcessingError::Failure("创建音频完成事件失败。".into()));
    }
    let shared = Arc::new(AudioShared {
        logs: Mutex::new(VecDeque::new()),
        active: AtomicBool::new(false),
        failed: AtomicBool::new(false),
        cancelled: AtomicBool::new(false),
        queued_bytes: AtomicI64::new(0),
        last_hardware_bytes: Mutex::new(0),
        has_hardware_clock: AtomicBool::new(false),
        wave_out: AtomicUsize::new(0),
        done_event: AtomicUsize::new(done_event as usize),
    });
    let child = Arc::new(Mutex::new(Some(child)));
    let shared_for_pump = Arc::clone(&shared);
    let child_for_pump = Arc::clone(&child);
    let event_addr = done_event as usize;
    let mut session = AudioSession {
        shared,
        child,
        pump: None,
        done_event: event_addr,
        start_ms,
    };
    let pump = thread::Builder::new()
        .name("player-audio-pump".into())
        .spawn(move || {
            pump_main(
                stdout,
                stderr,
                shared_for_pump,
                child_for_pump,
                event_addr,
                request.device_id,
                start_ms,
            );
        })
        .map_err(|error| ProcessingError::Failure(format!("启动音频线程失败：{error}")))?;
    session.pump = Some(pump);
    let session_id = super::register(SessionKind::Audio(Mutex::new(session)))?;
    Ok(serde_json::to_value(StartResponse { session_id })
        .map_err(|error| ProcessingError::Failure(error.to_string()))?)
}

fn read_aligned(
    stream: &mut ChildStdout,
    destination: &mut [u8],
    carry: &mut [u8; BLOCK_ALIGN],
    carry_len: &mut usize,
    shared: &AudioShared,
) -> Result<usize, String> {
    let mut total = 0usize;
    if *carry_len > 0 {
        destination[..*carry_len].copy_from_slice(&carry[..*carry_len]);
        total = *carry_len;
        *carry_len = 0;
    }
    while total < destination.len() {
        if shared.cancelled.load(Ordering::SeqCst) {
            return Ok(0);
        }
        match stream.read(&mut destination[total..]) {
            Ok(0) => break,
            Ok(count) => {
                total += count;
                if total >= BUFFER_BYTES / 2 {
                    break;
                }
            }
            Err(error) => {
                if shared.cancelled.load(Ordering::SeqCst) {
                    return Ok(0);
                }
                return Err(format!("读取音频失败：{error}"));
            }
        }
    }
    let remainder = total % BLOCK_ALIGN;
    if remainder != 0 {
        total -= remainder;
        carry[..remainder].copy_from_slice(&destination[total..total + remainder]);
        *carry_len = remainder;
    }
    Ok(total)
}

fn wait_event(event: usize, milliseconds: u32) {
    if event != 0 {
        unsafe {
            WaitForSingleObject(event as *mut c_void, milliseconds);
        }
    } else {
        thread::sleep(Duration::from_millis(milliseconds as u64));
    }
}

fn submit_header(wave_out: usize, header: *mut WaveHdr, byte_count: u32) -> Result<(), String> {
    unsafe {
        (*header).buffer_length = byte_count;
        (*header).flags = 0;
    }
    let size = size_of::<WaveHdr>() as u32;
    let prepared = unsafe { waveOutPrepareHeader(wave_out, header, size) };
    if prepared != MMSYSERR_NOERROR {
        return Err(format!("waveOutPrepareHeader 失败：{prepared}"));
    }
    let written = unsafe { waveOutWrite(wave_out, header, size) };
    if written != MMSYSERR_NOERROR {
        unsafe {
            waveOutUnprepareHeader(wave_out, header, size);
        }
        return Err(format!("waveOutWrite 失败：{written}"));
    }
    Ok(())
}

fn reclaim_done(
    wave_out: usize,
    headers: &mut [WaveHdr],
    in_flight: &mut [bool],
    header_size: u32,
) {
    for index in 0..headers.len() {
        if !in_flight[index] {
            continue;
        }
        if (headers[index].flags & WHDR_DONE) != 0 {
            unsafe {
                waveOutUnprepareHeader(wave_out, &mut headers[index], header_size);
            }
            in_flight[index] = false;
        }
    }
}

fn stop_process(slot: &Arc<Mutex<Option<Child>>>) {
    let mut guard = match slot.lock() {
        Ok(guard) => guard,
        Err(error) => error.into_inner(),
    };
    let Some(child) = guard.as_mut() else {
        return;
    };
    if !matches!(child.try_wait(), Ok(Some(_))) {
        let _ = child.kill();
        let start = Instant::now();
        loop {
            if matches!(child.try_wait(), Ok(Some(_))) {
                break;
            }
            if start.elapsed() >= Duration::from_millis(1500) {
                break;
            }
            thread::sleep(Duration::from_millis(2));
        }
    }
}

struct WaveDevice {
    wave_out: usize,
    headers: Vec<WaveHdr>,
    _buffers: Vec<Vec<u8>>,
    shared: Arc<AudioShared>,
}

impl Drop for WaveDevice {
    fn drop(&mut self) {
        unsafe {
            waveOutReset(self.wave_out);
            for header in self.headers.iter_mut() {
                if (header.flags & WHDR_PREPARED) != 0 {
                    waveOutUnprepareHeader(
                        self.wave_out,
                        header as *mut WaveHdr,
                        size_of::<WaveHdr>() as u32,
                    );
                }
            }
            waveOutClose(self.wave_out);
        }
        self.shared.wave_out.store(0, Ordering::SeqCst);
    }
}

fn pump_main(
    mut stdout: ChildStdout,
    stderr: Option<std::process::ChildStderr>,
    shared: Arc<AudioShared>,
    child: Arc<Mutex<Option<Child>>>,
    done_event: usize,
    device_id: u32,
    _start_ms: i64,
) {
    let stderr_buffer = Arc::new(Mutex::new(Vec::<u8>::new()));
    let stderr_thread = stderr.map(|mut stream| {
        let buffer = Arc::clone(&stderr_buffer);
        thread::spawn(move || {
            let mut chunk = [0u8; 8192];
            loop {
                match stream.read(&mut chunk) {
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

    let outcome: Result<Option<WaveDevice>, String> = (|| {
        let mut carry = [0u8; BLOCK_ALIGN];
        let mut carry_len = 0usize;
        let mut first_chunk = vec![0u8; BUFFER_BYTES];
        let first_read = read_aligned(&mut stdout, &mut first_chunk, &mut carry, &mut carry_len, &shared)?;
        if first_read <= 0 {
            shared.log("LUT 音频预览：当前素材无音轨或未解码到 PCM 数据。");
            return Ok(None);
        }

        let format = WaveFormatEx {
            format_tag: 1,
            channels: CHANNELS,
            samples_per_sec: SAMPLE_RATE,
            avg_bytes_per_sec: BYTES_PER_SECOND as u32,
            block_align: BLOCK_ALIGN as u16,
            bits_per_sample: BITS_PER_SAMPLE,
            cb_size: 0,
        };
        let mut wave_out: usize = 0;
        let open_result = unsafe {
            waveOutOpen(
                &mut wave_out,
                device_id,
                &format,
                done_event,
                0,
                CALLBACK_EVENT,
            )
        };
        if open_result != MMSYSERR_NOERROR || wave_out == 0 {
            shared.failed.store(true, Ordering::SeqCst);
            shared.log(format!(
                "LUT 音频设备打开失败 (waveOutOpen={open_result})，回退静音时钟。"
            ));
            return Ok(None);
        }
        if shared.cancelled.load(Ordering::SeqCst) {
            unsafe {
                waveOutClose(wave_out);
            }
            return Ok(None);
        }
        shared.wave_out.store(wave_out, Ordering::SeqCst);

        let header_size = size_of::<WaveHdr>() as u32;
        let mut buffers: Vec<Vec<u8>> = (0..BUFFER_COUNT)
            .map(|_| vec![0u8; BUFFER_BYTES])
            .collect();
        let mut headers: Vec<WaveHdr> = (0..BUFFER_COUNT)
            .map(|index| {
                let mut header = WaveHdr::default();
                header.lp_data = buffers[index].as_mut_ptr();
                header.buffer_length = BUFFER_BYTES as u32;
                header
            })
            .collect();
        let mut in_flight = [false; BUFFER_COUNT];

        buffers[0][..first_read].copy_from_slice(&first_chunk[..first_read]);
        submit_header(wave_out, &mut headers[0] as *mut WaveHdr, first_read as u32)?;
        in_flight[0] = true;
        shared.queued_bytes.fetch_add(first_read as i64, Ordering::SeqCst);
        shared.active.store(true, Ordering::SeqCst);

        let mut next_index = 1usize;
        let mut eof = false;
        while !shared.cancelled.load(Ordering::SeqCst) && !eof {
            while in_flight[next_index] && !shared.cancelled.load(Ordering::SeqCst) {
                if (headers[next_index].flags & WHDR_DONE) != 0 {
                    unsafe {
                        waveOutUnprepareHeader(wave_out, &mut headers[next_index], header_size);
                    }
                    in_flight[next_index] = false;
                    break;
                }
                reclaim_done(wave_out, &mut headers, &mut in_flight, header_size);
                if in_flight[next_index] {
                    wait_event(done_event, 25);
                }
            }
            if shared.cancelled.load(Ordering::SeqCst) {
                break;
            }
            let bytes_read = read_aligned(
                &mut stdout,
                &mut buffers[next_index],
                &mut carry,
                &mut carry_len,
                &shared,
            )?;
            if bytes_read <= 0 {
                eof = true;
                break;
            }
            submit_header(
                wave_out,
                &mut headers[next_index] as *mut WaveHdr,
                bytes_read as u32,
            )?;
            in_flight[next_index] = true;
            shared
                .queued_bytes
                .fetch_add(bytes_read as i64, Ordering::SeqCst);
            next_index = (next_index + 1) % BUFFER_COUNT;
        }
        if eof && !shared.cancelled.load(Ordering::SeqCst) {
            while !shared.cancelled.load(Ordering::SeqCst) && in_flight.iter().any(|value| *value) {
                reclaim_done(wave_out, &mut headers, &mut in_flight, header_size);
                if in_flight.iter().any(|value| *value) {
                    wait_event(done_event, 25);
                }
            }
        }
        Ok(Some(WaveDevice {
            wave_out,
            headers,
            _buffers: buffers,
            shared: Arc::clone(&shared),
        }))
    })();

    let device = match outcome {
        Ok(device) => device,
        Err(error) => {
            if !shared.cancelled.load(Ordering::SeqCst) {
                shared.failed.store(true, Ordering::SeqCst);
                shared.log("LUT 音频播放异常，已回退静音时钟：".to_owned() + &error);
            }
            None
        }
    };
    shared.active.store(false, Ordering::SeqCst);
    stop_process(&child);
    drop(device);
    if let Some(handle) = stderr_thread {
        let _ = handle.join();
    }
    if let Ok(guard) = stderr_buffer.lock() {
        let text = String::from_utf8_lossy(&guard);
        let trimmed = text.trim();
        if !trimmed.is_empty() && !shared.cancelled.load(Ordering::SeqCst) {
            shared.log("LUT 音频 FFmpeg：".to_owned() + trimmed);
        }
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SessionRequest {
    session_id: u64,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PollResponse {
    logs: Vec<String>,
    active: bool,
    failed: bool,
    queued_bytes: i64,
    position_ms: Option<i64>,
}

fn audio_of<'a>(
    session: &'a super::Session,
) -> Result<std::sync::MutexGuard<'a, AudioSession>, ProcessingError> {
    match &session.kind {
        SessionKind::Audio(lock) => lock
            .lock()
            .map_err(|_| ProcessingError::Failure("音频会话状态损坏。".into())),
        _ => Err(ProcessingError::Failure("播放会话类型不匹配。".into())),
    }
}

pub(crate) fn poll(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    cancel.check()?;
    let request: SessionRequest = parse_request(payload)?;
    with_session(request.session_id, |session| {
        let guard = audio_of(session)?;
        let shared = &guard.shared;
        let logs = shared
            .logs
            .lock()
            .map(|mut queue| queue.drain(..).collect::<Vec<_>>())
            .unwrap_or_default();
        let active = shared.active.load(Ordering::SeqCst)
            && !shared.failed.load(Ordering::SeqCst)
            && !shared.cancelled.load(Ordering::SeqCst);
        let response = PollResponse {
            logs,
            active,
            failed: shared.failed.load(Ordering::SeqCst),
            queued_bytes: shared.queued_bytes.load(Ordering::SeqCst),
            position_ms: shared.position_ms(guard.start_ms),
        };
        serde_json::to_value(response)
            .map_err(|error| ProcessingError::Failure(error.to_string()))
    })
}

pub(crate) fn state(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    cancel.check()?;
    let request: SessionRequest = parse_request(payload)?;
    with_session(request.session_id, |session| {
        let guard = audio_of(session)?;
        let shared = &guard.shared;
        let active = shared.active.load(Ordering::SeqCst)
            && !shared.failed.load(Ordering::SeqCst)
            && !shared.cancelled.load(Ordering::SeqCst);
        Ok(serde_json::json!({
            "active": active,
            "failed": shared.failed.load(Ordering::SeqCst),
            "queuedBytes": shared.queued_bytes.load(Ordering::SeqCst),
            "positionMs": shared.position_ms(guard.start_ms),
        }))
    })
}

pub(crate) fn cancel(
    payload: Value,
    _binary: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let _ = cancel;
    let request: SessionRequest = parse_request(payload)?;
    with_session(request.session_id, |session| {
        let guard = audio_of(session)?;
        guard.wake();
        Ok(Value::Null)
    })
}
