use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ItemOutcome<T> {
    Done(T),
    Failed(String),
    Cancelled,
    TimedOut,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
#[serde(bound(deserialize = "T: Deserialize<'de>"))]
pub struct Batch<T> {
    #[serde(default)]
    pub worker_threads: u32,
    #[serde(default)]
    pub items: Vec<BatchItem<T>>,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
#[serde(bound(deserialize = "T: Deserialize<'de>"))]
pub struct BatchItem<T> {
    pub index: usize,
    pub ok: bool,
    #[serde(default)]
    pub cancelled: bool,
    #[serde(default)]
    pub timed_out: bool,
    #[serde(default)]
    pub error: Option<String>,
    #[serde(default)]
    pub data: Option<T>,
}

impl<T> BatchItem<T> {
    pub fn into_outcome(self) -> ItemOutcome<T> {
        if self.ok {
            match self.data {
                Some(data) => ItemOutcome::Done(data),
                None => ItemOutcome::Failed("批次项标记成功但缺少数据".to_string()),
            }
        } else if self.cancelled {
            ItemOutcome::Cancelled
        } else if self.timed_out {
            ItemOutcome::TimedOut
        } else {
            ItemOutcome::Failed(self.error.unwrap_or_else(|| "处理失败。".to_string()))
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[derive(Debug, Clone, PartialEq, Eq, Deserialize, Serialize)]
    struct Sample {
        size: u32,
    }

    #[test]
    fn batch_item_maps_all_four_outcomes() {
        let raw = json!({
            "workerThreads": 4,
            "items": [
                {"index": 0, "ok": true, "cancelled": false, "timedOut": false, "error": null, "data": {"size": 7}},
                {"index": 1, "ok": false, "cancelled": false, "timedOut": false, "error": "坏数据", "data": null},
                {"index": 2, "ok": false, "cancelled": true, "timedOut": false, "error": "操作已取消。", "data": null},
                {"index": 3, "ok": false, "cancelled": false, "timedOut": true, "error": "操作超时。", "data": null}
            ]
        });
        let batch: Batch<Sample> = serde_json::from_value(raw).expect("deserialize batch");
        assert_eq!(batch.worker_threads, 4);
        let outcomes: Vec<_> = batch
            .items
            .into_iter()
            .map(BatchItem::into_outcome)
            .collect();
        assert_eq!(
            outcomes,
            vec![
                ItemOutcome::Done(Sample { size: 7 }),
                ItemOutcome::Failed("坏数据".to_string()),
                ItemOutcome::Cancelled,
                ItemOutcome::TimedOut,
            ]
        );
    }
}
