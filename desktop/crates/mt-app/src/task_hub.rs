use crate::pages::PageId;
use mt_backend::CancelToken;
use std::collections::BTreeMap;
use std::fmt;
use std::sync::{Arc, Mutex};

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum HubError {
    Stopping,
    InstallReserved,
}

impl fmt::Display for HubError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Stopping => write!(f, "程序正在安全退出，不能启动新任务。"),
            Self::InstallReserved => write!(f, "正在准备安装更新，请稍后再开始任务。"),
        }
    }
}

impl std::error::Error for HubError {}

#[derive(Debug, Clone, PartialEq)]
pub struct TaskSnapshot {
    pub id: u64,
    pub page: PageId,
    pub title: String,
    pub percent: Option<f64>,
    pub detail: String,
    pub show_in_titlebar: bool,
}

struct Inner {
    next_id: u64,
    tasks: BTreeMap<u64, TaskSnapshot>,
    install_reserved: bool,
    stopping: bool,
    waiters: Vec<smol::channel::Sender<()>>,
}

/// 跨线程后台任务中心（严格照 `StudioTaskHub.cs` 与 FOUNDATION §4.4 移植）。
#[derive(Clone)]
pub struct TaskHub {
    inner: Arc<Mutex<Inner>>,
    shutdown: CancelToken,
}

impl Default for TaskHub {
    fn default() -> Self {
        Self::new()
    }
}

impl TaskHub {
    pub fn new() -> Self {
        Self {
            inner: Arc::new(Mutex::new(Inner {
                next_id: 0,
                tasks: BTreeMap::new(),
                install_reserved: false,
                stopping: false,
                waiters: Vec::new(),
            })),
            shutdown: CancelToken::new(),
        }
    }

    pub fn shutdown_token(&self) -> CancelToken {
        self.shutdown.clone()
    }

    pub fn begin(
        &self,
        page: PageId,
        title: impl Into<String>,
        show_in_titlebar: bool,
    ) -> Result<TaskHandle, HubError> {
        let mut inner = self.inner.lock().unwrap_or_else(|e| e.into_inner());
        if inner.stopping {
            return Err(HubError::Stopping);
        }
        if inner.install_reserved {
            return Err(HubError::InstallReserved);
        }
        inner.next_id += 1;
        let id = inner.next_id;
        inner.tasks.insert(
            id,
            TaskSnapshot {
                id,
                page,
                title: title.into(),
                percent: None,
                detail: String::new(),
                show_in_titlebar,
            },
        );
        Ok(TaskHandle {
            hub: Some(self.clone()),
            id,
        })
    }

    pub fn snapshot(&self) -> Vec<TaskSnapshot> {
        let inner = self.inner.lock().unwrap_or_else(|e| e.into_inner());
        inner.tasks.values().cloned().collect()
    }

    /// 与 `begin` 共用同一把锁，有任务或正在退出时返回 `None`。
    pub fn try_reserve_install(&self) -> Option<InstallReservation> {
        let mut inner = self.inner.lock().unwrap_or_else(|e| e.into_inner());
        if inner.stopping || inner.install_reserved || !inner.tasks.is_empty() {
            return None;
        }
        inner.install_reserved = true;
        Some(InstallReservation {
            hub: Some(self.clone()),
        })
    }

    /// 置退出标志、触发统一取消令牌，并返回等待全部任务注销的 Future。
    pub fn stop(&self) -> impl std::future::Future<Output = ()> + Send + 'static {
        self.shutdown.cancel();
        let rx = {
            let mut inner = self.inner.lock().unwrap_or_else(|e| e.into_inner());
            inner.stopping = true;
            if inner.tasks.is_empty() {
                None
            } else {
                let (tx, rx) = smol::channel::bounded(1);
                inner.waiters.push(tx);
                Some(rx)
            }
        };
        async move {
            if let Some(rx) = rx {
                let _ = rx.recv().await;
            }
        }
    }

    fn report(&self, id: u64, percent: Option<f64>, detail: &str) {
        let mut inner = self.inner.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(task) = inner.tasks.get_mut(&id) {
            task.percent = percent
                .filter(|p| p.is_finite())
                .map(|p| p.clamp(0.0, 100.0));
            task.detail = detail.to_string();
        }
    }

    fn end(&self, id: u64) {
        let waiters = {
            let mut inner = self.inner.lock().unwrap_or_else(|e| e.into_inner());
            inner.tasks.remove(&id);
            if inner.stopping && inner.tasks.is_empty() {
                std::mem::take(&mut inner.waiters)
            } else {
                Vec::new()
            }
        };
        for tx in waiters {
            let _ = tx.try_send(());
        }
    }

    fn release_install(&self) {
        let mut inner = self.inner.lock().unwrap_or_else(|e| e.into_inner());
        inner.install_reserved = false;
    }
}

pub struct TaskHandle {
    hub: Option<TaskHandleOwner>,
    id: u64,
}

type TaskHandleOwner = TaskHub;

impl TaskHandle {
    pub fn report(&self, percent: Option<f64>, detail: impl AsRef<str>) {
        if let Some(hub) = &self.hub {
            hub.report(self.id, percent, detail.as_ref());
        }
    }

    pub fn shutdown(&self) -> CancelToken {
        match &self.hub {
            Some(hub) => hub.shutdown_token(),
            None => {
                let tok = CancelToken::new();
                tok.cancel();
                tok
            }
        }
    }
}

impl Drop for TaskHandle {
    fn drop(&mut self) {
        if let Some(hub) = self.hub.take() {
            hub.end(self.id);
        }
    }
}

pub struct InstallReservation {
    hub: Option<TaskHub>,
}

impl Drop for InstallReservation {
    fn drop(&mut self) {
        if let Some(hub) = self.hub.take() {
            hub.release_install();
        }
    }
}

/// 按 DESIGN.md 规则格式化顶栏后台任务胶囊文案：
/// 优先显示不在当前页的任务；有总量写 `标题 百分比%`，无总量写 `标题…`，多任务追加 ` +N`。
pub fn format_capsule(
    snapshots: &[TaskSnapshot],
    current_page: PageId,
) -> Option<(PageId, String)> {
    let visible: Vec<&TaskSnapshot> = snapshots.iter().filter(|s| s.show_in_titlebar).collect();
    if visible.is_empty() {
        return None;
    }
    let primary = visible
        .iter()
        .copied()
        .find(|s| s.page != current_page)
        .unwrap_or(visible[0]);
    let mut text = match primary.percent {
        Some(p) => format!("{} {:.0}%", primary.title, p.round()),
        None => format!("{}…", primary.title),
    };
    if visible.len() > 1 {
        text.push_str(&format!(" +{}", visible.len() - 1));
    }
    Some((primary.page, text))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn task_lifecycle_install_lock_and_capsule_formatting() {
        let hub = TaskHub::new();
        let h1 = hub
            .begin(PageId::FormatConvert, "格式转换", true)
            .expect("begin h1");
        h1.report(Some(123.0), "clamped");
        assert_eq!(hub.snapshot()[0].percent, Some(100.0));
        h1.report(Some(f64::NAN), "indet");
        assert_eq!(hub.snapshot()[0].percent, None);
        h1.report(Some(42.4), "running");

        // 有任务时预留安装必须失败
        assert!(hub.try_reserve_install().is_none());

        let h2 = hub
            .begin(PageId::Ingest, "收卡拷贝", true)
            .expect("begin h2");
        // 当前在格式转换页时，优先显示不在当前页的收卡任务
        let (target, label) =
            format_capsule(&hub.snapshot(), PageId::FormatConvert).expect("capsule");
        assert_eq!(target, PageId::Ingest);
        assert_eq!(label, "收卡拷贝… +1");

        drop(h2);
        drop(h1);
        assert!(hub.snapshot().is_empty());

        // 无任务时可预留安装，且预留期间拒绝新任务
        let guard = hub.try_reserve_install().expect("reserve ok");
        assert_eq!(
            hub.begin(PageId::Home, "测试", true).err(),
            Some(HubError::InstallReserved)
        );
        drop(guard);
        assert!(hub.begin(PageId::Home, "测试", true).is_ok());
    }

    #[test]
    fn stop_cancels_shutdown_token_and_waits_for_drain() {
        let hub = TaskHub::new();
        let handle = hub.begin(PageId::Sorter, "素材整理", true).expect("begin");
        let tok = handle.shutdown();
        assert!(!tok.is_cancelled());

        let drain = hub.stop();
        assert!(tok.is_cancelled());
        assert_eq!(
            hub.begin(PageId::Home, "拒绝", true).err(),
            Some(HubError::Stopping)
        );

        let worker = std::thread::spawn(move || {
            std::thread::sleep(std::time::Duration::from_millis(20));
            drop(handle);
        });
        smol::block_on(drain);
        worker.join().expect("join");
        assert!(hub.snapshot().is_empty());
    }
}
