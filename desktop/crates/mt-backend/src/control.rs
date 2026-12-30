use serde_json::Value;
use std::sync::Arc;
use std::sync::atomic::{AtomicI32, Ordering};

pub const STATUS_CONTINUE: i32 = 0;
pub const STATUS_CANCELLED: i32 = 1;
pub const STATUS_TIMED_OUT: i32 = 2;

/// 跨线程取消/超时令牌：0 继续、1 取消、2 超时，先到生效、后到不覆盖。
#[derive(Debug, Default, Clone)]
pub struct CancelToken {
    state: Arc<AtomicI32>,
}

impl CancelToken {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn cancel(&self) {
        let _ = self.state.compare_exchange(
            STATUS_CONTINUE,
            STATUS_CANCELLED,
            Ordering::SeqCst,
            Ordering::SeqCst,
        );
    }

    pub fn time_out(&self) {
        let _ = self.state.compare_exchange(
            STATUS_CONTINUE,
            STATUS_TIMED_OUT,
            Ordering::SeqCst,
            Ordering::SeqCst,
        );
    }

    pub fn status(&self) -> i32 {
        self.state.load(Ordering::SeqCst)
    }

    pub fn is_cancelled(&self) -> bool {
        self.status() == STATUS_CANCELLED
    }

    pub fn is_timed_out(&self) -> bool {
        self.status() == STATUS_TIMED_OUT
    }
}

#[derive(Default, Clone)]
pub struct CallControl<'a> {
    pub cancel: CancelToken,
    pub progress: Option<&'a (dyn Fn(Value) + Send + Sync)>,
}

impl<'a> CallControl<'a> {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn with_cancel(cancel: CancelToken) -> Self {
        Self {
            cancel,
            progress: None,
        }
    }

    pub fn with_progress(cancel: CancelToken, progress: &'a (dyn Fn(Value) + Send + Sync)) -> Self {
        Self {
            cancel,
            progress: Some(progress),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn first_stop_reason_wins() {
        let a = CancelToken::new();
        assert_eq!(a.status(), 0);
        a.cancel();
        a.time_out();
        assert_eq!(a.status(), 1);

        let b = CancelToken::new();
        b.time_out();
        b.cancel();
        assert_eq!(b.status(), 2);
    }
}
