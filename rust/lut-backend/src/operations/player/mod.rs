//! Player host operations: in-process libmpv software rendering, FFmpeg PAM
//! video preview decoding/pacing, and winmm audio host. Every session is owned
//! by a non-zero, never-reused id; `mt_backend_copy_frame` copies the current
//! frame into caller memory while holding the session lock.

mod audio;
mod mpv;
mod probe;
mod video;

use crate::{Cancellation, Handler, ProcessingError};
use serde_json::Value;
use std::collections::HashMap;
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Condvar, Mutex, OnceLock};

pub(crate) const OPERATIONS: &[(&str, Handler)] = &[
    ("player.mpv.probe", probe::mpv_probe),
    ("player.mpv.open", mpv::open),
    ("player.mpv.render", mpv::render),
    ("player.mpv.pause", mpv::pause),
    ("player.mpv.seek", mpv::seek),
    ("player.mpv.wait", mpv::wait),
    ("player.mpv.property", mpv::property),
    ("player.mpv.position", mpv::position),
    ("player.video.probe", probe::video_probe),
    ("player.video.open", video::open),
    ("player.video.next", video::next),
    ("player.video.audio_clock", video::audio_clock),
    ("player.audio.start", audio::start),
    ("player.audio.poll", audio::poll),
    ("player.audio.state", audio::state),
    ("player.audio.cancel", audio::cancel),
    ("player.close", close),
];

pub(crate) enum SessionKind {
    Mpv(Mutex<mpv::MpvSession>),
    Video(Mutex<video::VideoSession>),
    Audio(Mutex<audio::AudioSession>),
}

pub(crate) struct Session {
    pub kind: SessionKind,
    active: Mutex<usize>,
    active_cv: Condvar,
    closed: AtomicBool,
}

impl Session {
    fn new(kind: SessionKind) -> Self {
        Self {
            kind,
            active: Mutex::new(0),
            active_cv: Condvar::new(),
            closed: AtomicBool::new(false),
        }
    }

    pub fn is_closed(&self) -> bool {
        self.closed.load(Ordering::SeqCst)
    }

    pub fn wake(&self) {
        match &self.kind {
            SessionKind::Mpv(m) => {
                if let Ok(session) = m.lock() {
                    session.signal();
                }
            }
            SessionKind::Video(v) => {
                if let Ok(session) = v.lock() {
                    session.notify();
                }
            }
            SessionKind::Audio(a) => {
                if let Ok(session) = a.lock() {
                    session.wake();
                }
            }
        }
    }
}

static REGISTRY: OnceLock<Mutex<HashMap<u64, Arc<Session>>>> = OnceLock::new();
static NEXT_ID: AtomicU64 = AtomicU64::new(1);

fn registry() -> &'static Mutex<HashMap<u64, Arc<Session>>> {
    REGISTRY.get_or_init(|| Mutex::new(HashMap::new()))
}

pub(crate) fn register(kind: SessionKind) -> Result<u64, ProcessingError> {
    let mut map = registry().lock().map_err(poisoned)?;
    loop {
        let id = NEXT_ID.fetch_add(1, Ordering::SeqCst);
        if id == 0 {
            continue;
        }
        if map.contains_key(&id) {
            continue;
        }
        map.insert(id, Arc::new(Session::new(kind)));
        return Ok(id);
    }
}

fn poisoned<T>(_: T) -> ProcessingError {
    ProcessingError::Failure("播放会话状态损坏。".into())
}

struct ActiveGuard(Arc<Session>);

impl std::ops::Deref for ActiveGuard {
    type Target = Session;

    fn deref(&self) -> &Session {
        &self.0
    }
}

impl Drop for ActiveGuard {
    fn drop(&mut self) {
        if let Ok(mut active) = self.0.active.lock() {
            *active = active.saturating_sub(1);
            if *active == 0 {
                self.0.active_cv.notify_all();
            }
        }
    }
}

fn acquire(id: u64) -> Result<ActiveGuard, ProcessingError> {
    let map = registry().lock().map_err(poisoned)?;
    let Some(session) = map.get(&id).cloned() else {
        return Err(ProcessingError::Failure(format!("播放会话不存在或已关闭：{id}")));
    };
    // Active count is incremented under the registry lock so close() cannot
    // remove the entry and observe zero while an operation is starting.
    let mut active = session.active.lock().map_err(poisoned)?;
    if session.closed.load(Ordering::SeqCst) {
        return Err(ProcessingError::Failure(format!("播放会话不存在或已关闭：{id}")));
    }
    *active += 1;
    drop(active);
    drop(map);
    Ok(ActiveGuard(session))
}

pub(crate) fn with_session<T>(
    id: u64,
    f: impl FnOnce(&Session) -> Result<T, ProcessingError>,
) -> Result<T, ProcessingError> {
    let session = acquire(id)?;
    f(&session)
}

fn close(payload: Value, binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let _ = (binary, cancel);
    #[derive(serde::Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct Request {
        session_id: u64,
    }
    let request: Request = serde_json::from_value(payload)
        .map_err(|error| ProcessingError::Failure(format!("播放器请求无效：{error}")))?;
    close_session(request.session_id)
}

fn close_session(id: u64) -> Result<Value, ProcessingError> {
    let removed = {
        let mut map = registry().lock().map_err(poisoned)?;
        map.remove(&id)
    };
    let Some(session) = removed else {
        return Ok(serde_json::json!({ "closed": false }));
    };
    session.closed.store(true, Ordering::SeqCst);
    session.wake();
    {
        let mut active = session.active.lock().map_err(poisoned)?;
        while *active > 0 {
            active = session.active_cv.wait(active).map_err(poisoned)?;
        }
    }
    let payload = match &session.kind {
        SessionKind::Mpv(m) => {
            let mut guard = m.lock().map_err(poisoned)?;
            guard.shutdown();
            serde_json::json!({ "closed": true, "kind": "mpv" })
        }
        SessionKind::Video(v) => {
            let summary = {
                let mut guard = v.lock().map_err(poisoned)?;
                guard.shutdown();
                guard.snapshot()
            };
            serde_json::to_value(summary).map_err(|error| ProcessingError::Failure(error.to_string()))?
        }
        SessionKind::Audio(a) => {
            let mut guard = a.lock().map_err(poisoned)?;
            guard.shutdown();
            serde_json::json!({ "closed": true, "kind": "audio" })
        }
    };
    Ok(payload)
}

/// Copies the active playback frame into caller-owned memory.
///
/// Status codes: 0 success, -1 invalid argument, -2 missing/closed session,
/// -3 no valid frame, -4 internal error/panic.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mt_backend_copy_frame(
    session_id: u64,
    destination: *mut u8,
    byte_length: usize,
) -> i32 {
    if destination.is_null() || byte_length == 0 || byte_length > isize::MAX as usize {
        return -1;
    }
    let outcome = catch_unwind(AssertUnwindSafe(|| {
        let session = match acquire(session_id) {
            Ok(value) => value,
            Err(_) => return -2,
        };
        let result = match &session.kind {
            SessionKind::Mpv(m) => match m.lock() {
                Ok(guard) => guard.copy_frame(destination, byte_length),
                Err(_) => -4,
            },
            SessionKind::Video(v) => match v.lock() {
                Ok(guard) => guard.copy_frame(destination, byte_length),
                Err(_) => -4,
            },
            SessionKind::Audio(_) => -3,
        };
        result
    }));
    match outcome {
        Ok(code) => code,
        Err(_) => -4,
    }
}


#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::AtomicU64;

    #[test]
    fn close_wakes_a_pending_video_read_before_joining() {
        use std::time::{Duration, Instant};

        let session = video::test_session(vec![0; 16], 2, 2);
        let id = register(SessionKind::Video(Mutex::new(session))).unwrap();
        let read = std::thread::spawn(move || {
            video::next(serde_json::json!({"sessionId": id}), &[], &Cancellation::default())
        });
        let deadline = Instant::now() + Duration::from_secs(3);
        while *registry().lock().unwrap()[&id].active.lock().unwrap() == 0 {
            assert!(Instant::now() < deadline);
            std::thread::yield_now();
        }
        let (sender, receiver) = std::sync::mpsc::channel();
        std::thread::spawn(move || sender.send(close_session(id)).unwrap());
        assert!(receiver.recv_timeout(Duration::from_secs(3)).unwrap().is_ok());
        assert!(matches!(read.join().unwrap(), Err(ProcessingError::Failure(_))));
    }

    #[test]
    fn copy_frame_rejects_bad_arguments() {
        let mut buffer = [0u8; 16];
        let code = unsafe { mt_backend_copy_frame(999_999, std::ptr::null_mut(), 16) };
        assert_eq!(code, -1);
        let code = unsafe { mt_backend_copy_frame(999_999, buffer.as_mut_ptr(), 0) };
        assert_eq!(code, -1);
        let code = unsafe { mt_backend_copy_frame(999_999, buffer.as_mut_ptr(), usize::MAX) };
        assert_eq!(code, -1);
    }

    #[test]
    fn copy_frame_session_lifecycle_and_codes() {
        let width = 2usize;
        let height = 2usize;
        let data: Vec<u8> = (0..width * height * 4).map(|value| value as u8).collect();
        let session = video::test_session(data.clone(), width, height);
        let id = register(SessionKind::Video(Mutex::new(session))).unwrap();
        assert_ne!(id, 0);
        let mut target = vec![0u8; data.len()];
        // Wrong destination size is rejected as bad argument.
        assert_eq!(
            unsafe { mt_backend_copy_frame(id, target.as_mut_ptr(), data.len() - 1) },
            -1
        );
        // Correct copy returns 0 and transfers the exact bytes.
        assert_eq!(
            unsafe { mt_backend_copy_frame(id, target.as_mut_ptr(), data.len()) },
            0
        );
        assert_eq!(target, data);
        // Closing removes the session; ids are never reused.
        close_session(id).unwrap();
        assert_eq!(
            unsafe { mt_backend_copy_frame(id, target.as_mut_ptr(), data.len()) },
            -2
        );
        let next_id = register(SessionKind::Video(Mutex::new(video::test_session(
            vec![0u8; 16],
            2,
            2,
        ))))
        .unwrap();
        assert!(next_id > id);
        close_session(next_id).unwrap();
    }

    #[test]
    fn copy_frame_without_valid_frame_returns_minus_three() {
        let mut session = video::test_session(vec![0u8; 16], 2, 2);
        // Drop the active frame to simulate a session with no valid frame.
        session.clear_current();
        let id = register(SessionKind::Video(Mutex::new(session))).unwrap();
        let mut target = [0u8; 16];
        assert_eq!(
            unsafe { mt_backend_copy_frame(id, target.as_mut_ptr(), 16) },
            -3
        );
        close_session(id).unwrap();
    }

    #[test]
    fn ids_start_nonzero_and_are_unique() {
        static SEEN: AtomicU64 = AtomicU64::new(0);
        let id = NEXT_ID.load(Ordering::SeqCst);
        assert!(id >= 1);
        let previous = SEEN.swap(id, Ordering::SeqCst);
        assert_ne!(previous, id);
    }
}
