use crate::Backend;
use crate::control::{CallControl, CancelToken};
use crate::error::BackendError;
use serde_json::Value;
use std::collections::HashMap;
use std::num::NonZeroU64;
use std::sync::{Arc, Mutex};

type HandlerFn = Arc<dyn Fn(&Value) -> Result<Value, BackendError> + Send + Sync>;
type FrameHandlerFn = Arc<dyn Fn(u64, &mut [u8]) -> Result<(), BackendError> + Send + Sync>;

enum Scripted {
    Direct(HandlerFn),
    Steps {
        steps: Vec<Value>,
        result: Result<Value, String>,
    },
}

#[derive(Default)]
pub struct FakeBackend {
    handlers: Mutex<HashMap<String, Scripted>>,
    recorded: Mutex<Vec<(String, Value)>>,
    frame_handler: Mutex<Option<FrameHandlerFn>>,
}

impl FakeBackend {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn on_frame<F>(&self, handler: F)
    where
        F: Fn(u64, &mut [u8]) -> Result<(), BackendError> + Send + Sync + 'static,
    {
        if let Ok(mut g) = self.frame_handler.lock() {
            *g = Some(Arc::new(handler));
        }
    }

    pub fn on<F>(&self, op: impl Into<String>, handler: F)
    where
        F: Fn(&Value) -> Result<Value, BackendError> + Send + Sync + 'static,
    {
        if let Ok(mut map) = self.handlers.lock() {
            map.insert(op.into(), Scripted::Direct(Arc::new(handler)));
        }
    }

    pub fn on_steps(
        &self,
        op: impl Into<String>,
        steps: Vec<Value>,
        result: Result<Value, String>,
    ) {
        if let Ok(mut map) = self.handlers.lock() {
            map.insert(op.into(), Scripted::Steps { steps, result });
        }
    }

    pub fn calls(&self) -> Vec<(String, Value)> {
        self.recorded.lock().map(|g| g.clone()).unwrap_or_default()
    }
}

impl Backend for FakeBackend {
    fn call_raw(
        &self,
        op: &str,
        payload: Value,
        _binary: &[u8],
        ctl: &CallControl<'_>,
    ) -> Result<Value, BackendError> {
        if let Ok(mut rec) = self.recorded.lock() {
            rec.push((op.to_string(), payload.clone()));
        }

        let check_stop = || -> Result<(), BackendError> {
            match ctl.cancel.status() {
                0 => Ok(()),
                1 => Err(BackendError::Cancelled { partial: None }),
                _ => Err(BackendError::TimedOut { partial: None }),
            }
        };
        check_stop()?;

        let scripted = {
            let map = self
                .handlers
                .lock()
                .map_err(|_| BackendError::Protocol("FakeBackend 锁损坏".to_string()))?;
            match map.get(op) {
                Some(Scripted::Direct(f)) => Some(Ok(f.clone())),
                Some(Scripted::Steps { steps, result }) => {
                    Some(Err((steps.clone(), result.clone())))
                }
                None => None,
            }
        };

        match scripted {
            Some(Ok(handler)) => {
                let res = handler(&payload);
                check_stop()?;
                res
            }
            Some(Err((steps, result))) => {
                for step in steps {
                    check_stop()?;
                    if let Some(cb) = ctl.progress {
                        cb(step);
                    }
                    check_stop()?;
                }
                check_stop()?;
                result.map_err(|message| BackendError::Failed {
                    message,
                    partial: None,
                })
            }
            None => Err(BackendError::Failed {
                message: format!("未知后端操作：{op}"),
                partial: None,
            }),
        }
    }

    fn copy_session_frame(&self, session: NonZeroU64, rgba: &mut [u8]) -> Result<(), BackendError> {
        let handler = self.frame_handler.lock().ok().and_then(|g| g.clone());
        if let Some(f) = handler {
            f(session.get(), rgba)
        } else {
            // 默认填充中性灰不透明测试像素
            for chunk in rgba.as_chunks_mut::<4>().0 {
                chunk[0] = 128;
                chunk[1] = 128;
                chunk[2] = 128;
                chunk[3] = 255;
            }
            Ok(())
        }
    }

    fn render_lut_rgba_cpu(
        &self,
        pixels: &mut [u8],
        _values_rgb_f32: &[f32],
        _size: u32,
        _domain: [f32; 6],
        _strength: f32,
        flags: u32,
        cancel: &CancelToken,
    ) -> Result<(), BackendError> {
        if cancel.status() != 0 {
            return Err(BackendError::Cancelled { partial: None });
        }
        if (flags & 1) != 0 {
            for px in pixels.as_chunks_mut::<4>().0 {
                let r = px[0];
                let g = px[1];
                let b = px[2];
                let a = px[3] as u16;
                px[0] = ((b as u16 * a + 127) / 255) as u8;
                px[1] = ((g as u16 * a + 127) / 255) as u8;
                px[2] = ((r as u16 * a + 127) / 255) as u8;
            }
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::control::CancelToken;
    use serde_json::json;

    #[test]
    fn unknown_operation_matches_real_backend_message() {
        let fake = FakeBackend::new();
        let err = fake
            .call_raw("does.not.exist", json!({}), &[], &CallControl::new())
            .expect_err("expected failure");
        match err {
            BackendError::Failed { message, partial } => {
                assert_eq!(message, "未知后端操作：does.not.exist");
                assert!(partial.is_none());
            }
            other => panic!("unexpected error: {other:?}"),
        }
    }

    #[test]
    fn on_steps_reports_progress_and_honors_cancel() {
        let fake = FakeBackend::new();
        fake.on_steps(
            "demo.step",
            vec![json!({"p": 10}), json!({"p": 50}), json!({"p": 90})],
            Ok(json!({"done": true})),
        );
        let cancel = CancelToken::new();
        let cancel_in_cb = cancel.clone();
        let seen = Mutex::new(Vec::new());
        let cb = |v: Value| {
            if let Ok(mut g) = seen.lock() {
                g.push(v.clone());
            }
            if v["p"] == 50 {
                cancel_in_cb.cancel();
            }
        };
        let err = fake
            .call_raw(
                "demo.step",
                json!({"k": 1}),
                &[],
                &CallControl::with_progress(cancel, &cb),
            )
            .expect_err("expected cancel");
        assert!(matches!(err, BackendError::Cancelled { .. }));
        assert_eq!(seen.lock().expect("lock").len(), 2);
        assert_eq!(fake.calls().len(), 1);
    }
}
