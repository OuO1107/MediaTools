//! 方向模型 ONNX Runtime 推理：DirectML 初始化或执行失败时显式报错。
//! 每个分类器持有独立会话，复用、模型换代与闲置回收沿用上层共享租约的生命周期。

use crate::{Cancellation, ProcessingError};
use ort::{ep, session::Session, value::TensorRef};
use serde::Deserialize;
use serde_json::{Value, json};
use std::collections::HashMap;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex, MutexGuard, OnceLock};
use windows::Win32::Graphics::Dxgi::{
    CreateDXGIFactory1, DXGI_ADAPTER_FLAG_SOFTWARE, IDXGIFactory1,
};

const CLASS_COUNT: usize = 4;
const VALUES: usize = 3 * 384 * 384;
const FRAME_BYTES: usize = VALUES * std::mem::size_of::<f32>();

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct OpenRequest {
    model_path: PathBuf,
    runtime_path: PathBuf,
    enable_direct_ml: bool,
    direct_ml_device_id: i32,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CloseRequest {
    session_id: u64,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct OnnxBatchRequest {
    session_id: u64,
    items: Vec<OnnxItemRequest>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct OnnxItemRequest {
    index: usize,
    offset_bytes: usize,
    length_bytes: usize,
}

struct SessionInfo {
    used_direct_ml: bool,
    adapter: String,
    device_id: i32,
    execution_provider: &'static str,
}

struct ActiveSession {
    session: Session,
    info: SessionInfo,
    profiling: bool,
    closed: bool,
}

#[derive(Default)]
struct Engine {
    runtime: Option<PathBuf>,
    environment: Option<ort::environment::Environment>,
    next_id: u64,
    sessions: HashMap<u64, Arc<Mutex<ActiveSession>>>,
}

fn engine() -> Result<MutexGuard<'static, Engine>, ProcessingError> {
    static ENGINE: OnceLock<Mutex<Engine>> = OnceLock::new();
    ENGINE
        .get_or_init(Default::default)
        .lock()
        .map_err(|_| ProcessingError::Failure("ONNX 运行库状态异常。".into()))
}

impl Engine {
    fn environment(
        &mut self,
        runtime: &Path,
    ) -> Result<&ort::environment::Environment, ProcessingError> {
        let canonical = fs::canonicalize(runtime)
            .map_err(|error| format!("无法解析 ONNX Runtime 路径：{error}"))?;
        if self
            .runtime
            .as_ref()
            .is_some_and(|loaded| loaded != &canonical)
        {
            return Err("不能在同一进程切换 ONNX Runtime。".to_string().into());
        }
        if self.environment.is_none() {
            let builder = ort::init_from(runtime).map_err(|error| {
                format!("加载 ONNX Runtime 失败（{}）：{error}", runtime.display())
            })?;
            let environment = builder
                .with_name("MediaTools Rust Backend ONNX Runtime")
                .build()
                .map_err(|error| format!("初始化 ONNX Runtime 环境失败：{error}"))?;
            self.environment = Some(environment);
            self.runtime = Some(canonical);
        }
        Ok(self.environment.as_ref().expect("ONNX Runtime 已初始化"))
    }
}

fn direct_ml_adapter_name(device_id: i32) -> Result<String, ProcessingError> {
    let index = u32::try_from(device_id)
        .map_err(|_| ProcessingError::Failure(format!("DirectML deviceId 无效：{device_id}")))?;
    // 与生产 C# 的 EnumAdapters1 使用同一个 DXGI 序号，拒绝软件设备。
    let description = unsafe {
        let factory: IDXGIFactory1 = CreateDXGIFactory1()
            .map_err(|error| ProcessingError::Failure(format!("创建 DXGI 工厂失败：{error}")))?;
        let adapter = factory.EnumAdapters1(index).map_err(|error| {
            ProcessingError::Failure(format!("枚举 DirectML 适配器 {device_id} 失败：{error}"))
        })?;
        adapter.GetDesc1().map_err(|error| {
            ProcessingError::Failure(format!(
                "读取 DirectML 适配器 {device_id} 信息失败：{error}"
            ))
        })?
    };
    if description.Flags & DXGI_ADAPTER_FLAG_SOFTWARE.0 as u32 != 0 {
        return Err(ProcessingError::Failure(format!(
            "DirectML 适配器 {device_id} 是软件设备，不能用于硬件推理。"
        )));
    }
    let name = description
        .Description
        .split(|c| *c == 0)
        .next()
        .unwrap_or(&[]);
    let name = String::from_utf16(name)
        .map_err(|error| ProcessingError::Failure(format!("DirectML 适配器名称无效：{error}")))?;
    if name.is_empty() {
        return Err(ProcessingError::Failure(format!(
            "DirectML 适配器 {device_id} 名称为空。"
        )));
    }
    Ok(name)
}

fn commit_session(
    environment: &ort::environment::Environment,
    model_path: &Path,
    enable_direct_ml: bool,
    device_id: i32,
    profile: Option<&Path>,
) -> Result<Session, Box<dyn std::error::Error>> {
    let mut builder = Session::builder(environment)?
        .with_memory_pattern(false)?
        .with_parallel_execution(false)?
        .with_dimension_override("batch_size", 1)?;
    if let Some(prefix) = profile {
        builder = builder.with_profiling(prefix)?;
    }
    let session = if enable_direct_ml {
        let dml = ep::DirectML::default()
            .with_device_id(device_id)
            .build()
            .error_on_failure();
        builder
            .with_execution_providers([dml])?
            .with_disable_cpu_fallback()?
            .commit_from_file(model_path)?
    } else {
        builder.commit_from_file(model_path)?
    };
    if session.inputs().len() != 1 || session.outputs().len() != 1 {
        return Err("方向模型输入输出数量必须各为 1。".into());
    }
    Ok(session)
}

fn create_session(
    environment: &ort::environment::Environment,
    model_path: &Path,
    enable_direct_ml: bool,
    device_id: i32,
    profile: Option<&Path>,
) -> Result<ActiveSession, ProcessingError> {
    let info = if enable_direct_ml {
        SessionInfo {
            used_direct_ml: true,
            adapter: direct_ml_adapter_name(device_id)?,
            device_id,
            execution_provider: "DmlExecutionProvider",
        }
    } else {
        SessionInfo {
            used_direct_ml: false,
            adapter: "CPU".to_owned(),
            device_id: -1,
            execution_provider: "CPUExecutionProvider",
        }
    };
    let session = commit_session(
        environment,
        model_path,
        enable_direct_ml,
        device_id,
        profile,
    )
    .map_err(|error| {
        if enable_direct_ml {
            ProcessingError::Failure(format!(
                "创建 DirectML ONNX 推理会话失败（已禁用 CPU 回退）：{error}"
            ))
        } else {
            ProcessingError::Failure(format!("创建 CPU ONNX 推理会话失败：{error}"))
        }
    })?;
    Ok(ActiveSession {
        session,
        info,
        profiling: profile.is_some(),
        closed: false,
    })
}

pub(crate) fn open(
    payload: Value,
    _: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: OpenRequest = super::parse(payload, "sorter.onnx.open")?;
    for path in [&request.model_path, &request.runtime_path] {
        if !path.is_absolute() || !path.is_file() {
            return Err(format!(
                "模型和运行库必须指定已存在文件的绝对路径：{}",
                path.display()
            )
            .into());
        }
    }
    cancel.check()?;
    // 构建模型和调用宿主回调时不占用进程级注册表锁。
    let (id, environment) = {
        let mut state = engine()?;
        state.next_id = state
            .next_id
            .checked_add(1)
            .ok_or_else(|| "ONNX 会话编号已耗尽".to_owned())?;
        (
            state.next_id,
            state.environment(&request.runtime_path)?.clone(),
        )
    };
    // 仅显式启用的隔离诊断进程生成 ORT 节点记录，平时及计时轮不采样。
    let profile = std::env::var_os("MEDIATOOLS_TEST_ROOT")
        .map(PathBuf::from)
        .filter(|root| {
            root.is_absolute() && std::env::var("MEDIATOOLS_ONNX_PROFILE").as_deref() == Ok("1")
        })
        .map(|root| root.join(format!("onnx-{}-{id}", std::process::id())));
    let session = create_session(
        &environment,
        &request.model_path,
        request.enable_direct_ml,
        request.direct_ml_device_id,
        profile.as_deref(),
    )?;
    cancel.check()?;
    engine()?.sessions.insert(id, Arc::new(Mutex::new(session)));
    Ok(json!({"sessionId": id}))
}

pub(crate) fn close(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    let request: CloseRequest = super::parse(payload, "sorter.onnx.close")?;
    let removed = engine()?.sessions.remove(&request.session_id);
    if let Some(active) = removed {
        let mut active = active.lock().unwrap_or_else(|err| err.into_inner());
        // 已取得 Arc 的批次仍可能在帧间等待，先阻止新推理，再结束采样。
        active.closed = true;
        if active.profiling {
            active
                .session
                .end_profiling()
                .map_err(|error| format!("写入 ORT 诊断记录失败：{error}"))?;
        }
        return Ok(json!({"released": true}));
    }
    Ok(json!({"released": false}))
}

struct Scores {
    logits: [f32; CLASS_COUNT],
    probabilities: [f32; CLASS_COUNT],
    horizontal_score: f32,
    vertical_score: f32,
    decision: &'static str,
    confidence: f64,
}

fn normalize(weights: &mut [f64], maximum: f32) {
    // 对齐 OnnxOrientationClassifier：单精度作差，双精度 exp/求和，概率再转为单精度。
    for weight in weights.iter_mut() {
        *weight = f64::from(*weight as f32 - maximum).exp();
    }
    let total: f64 = weights.iter().sum();
    for weight in weights {
        *weight /= total;
    }
}

pub(crate) fn softmax(payload: Value, binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct Request {
        maximum_bits: u32,
    }
    cancel.check()?;
    let request: Request = super::parse(payload, "sorter.onnx.softmax")?;
    if binary.len() % size_of::<f32>() != 0 {
        return Err(ProcessingError::Failure("Softmax 输入长度无效。".into()));
    }
    let mut weights: Vec<f64> = binary.chunks_exact(4)
        .map(|bytes| f64::from(f32::from_le_bytes(bytes.try_into().unwrap())))
        .collect();
    normalize(&mut weights, f32::from_bits(request.maximum_bits));
    // 浮点位模式保留任意公开 API 输入产生的 NaN，避免 JSON 数值将它改成 null。
    let bits: Vec<u32> = weights.into_iter().map(|value| (value as f32).to_bits()).collect();
    Ok(json!(bits))
}

fn classify(logits: [f32; CLASS_COUNT]) -> Scores {
    let max = logits.into_iter().fold(f32::NEG_INFINITY, f32::max);
    let mut weights = logits.map(f64::from);
    normalize(&mut weights, max);
    let probabilities = weights.map(|value| value as f32);
    let horizontal_score = probabilities[0] + probabilities[2];
    let vertical_score = probabilities[1] + probabilities[3];
    let confidence = f64::from(horizontal_score.max(vertical_score));
    let decision = if confidence < 0.70 {
        "Review"
    } else if horizontal_score > vertical_score {
        "Horizontal"
    } else {
        "Vertical"
    };
    Scores {
        logits,
        probabilities,
        horizontal_score,
        vertical_score,
        decision,
        confidence,
    }
}

fn predict(session: &mut Session, values: &[f32]) -> Result<Scores, ProcessingError> {
    let tensor = TensorRef::from_array_view(([1usize, 3, 384, 384], values))
        .map_err(|error| ProcessingError::Failure(format!("创建 ONNX 输入张量失败：{error}")))?;
    let outputs = session
        .run(ort::inputs![tensor])
        .map_err(|error| ProcessingError::Failure(format!("ONNX 推理失败：{error}")))?;
    let (shape, data) = outputs[0]
        .try_extract_tensor::<f32>()
        .map_err(|error| ProcessingError::Failure(format!("读取 ONNX 输出失败：{error}")))?;
    if shape[..] != [1, CLASS_COUNT as i64] || data.len() != CLASS_COUNT {
        return Err(ProcessingError::Failure(format!(
            "方向模型输出形状必须为 [1, 4]，实际为 {:?}。",
            shape
        )));
    }
    if !data.iter().all(|value| value.is_finite()) {
        return Err(ProcessingError::Failure(
            "方向模型输出包含非有限数值。".to_owned(),
        ));
    }
    let mut logits = [0.0f32; CLASS_COUNT];
    logits.copy_from_slice(data);
    let scores = classify(logits);
    if !scores.probabilities.iter().all(|value| value.is_finite())
        || !scores.horizontal_score.is_finite()
        || !scores.vertical_score.is_finite()
        || !scores.confidence.is_finite()
    {
        return Err(ProcessingError::Failure(
            "方向模型概率结果包含非有限数值。".to_owned(),
        ));
    }
    Ok(scores)
}

fn frame<'a>(item: &OnnxItemRequest, binary: &'a [u8]) -> Result<&'a [f32], ProcessingError> {
    let offset = item.index.checked_mul(FRAME_BYTES);
    if item.length_bytes != FRAME_BYTES || offset != Some(item.offset_bytes) {
        return Err(format!("批次项 {} 的帧长度或偏移无效。", item.index).into());
    }
    let bytes = binary
        .get(item.offset_bytes..)
        .and_then(|rest| rest.get(..FRAME_BYTES))
        .ok_or_else(|| format!("批次项 {} 超出输入缓冲区。", item.index))?;
    // 仅支持 Windows x64 小端。f32 接受所有位模式，借用范围限于此次同步调用。
    let (prefix, values, suffix) = unsafe { bytes.align_to::<f32>() };
    if !prefix.is_empty() || !suffix.is_empty() || !values.iter().all(|value| value.is_finite()) {
        return Err(format!("批次项 {} 的输入未对齐或包含非有限数值。", item.index).into());
    }
    Ok(values)
}

fn prediction_value(scores: Scores, info: &SessionInfo) -> Value {
    let Scores {
        logits,
        probabilities,
        horizontal_score,
        vertical_score,
        decision,
        confidence,
    } = scores;
    json!({
        "logits": logits,
        "probabilities": probabilities,
        "horizontalScore": horizontal_score,
        "verticalScore": vertical_score,
        "decision": decision,
        "confidence": confidence,
        "usedDirectMl": info.used_direct_ml,
        "adapter": info.adapter,
        "deviceId": info.device_id,
        "executionProvider": info.execution_provider,
    })
}

pub(crate) fn run(
    request: OnnxBatchRequest,
    binary: &[u8],
    cancel: &Cancellation,
) -> Result<Vec<Result<Value, ProcessingError>>, ProcessingError> {
    cancel.check()?;
    if request.items.len().checked_mul(FRAME_BYTES) != Some(binary.len()) {
        return Err("ONNX 批次帧数与二进制输入长度不符。".to_string().into());
    }
    let shared = engine()?
        .sessions
        .get(&request.session_id)
        .cloned()
        .ok_or_else(|| "ONNX 会话不存在或已释放。".to_owned())?;
    let results = request
        .items
        .iter()
        .map(|item| {
            // 宿主回调允许重入 close，调用时不持有会话锁。
            cancel.check()?;
            let mut active = shared
                .lock()
                .map_err(|_| "ONNX 会话状态异常。".to_owned())?;
            if active.closed {
                return Err(ProcessingError::Failure("ONNX 会话已释放。".into()));
            }
            let values = frame(item, binary)?;
            let scores = predict(&mut active.session, values)?;
            Ok(prediction_value(scores, &active.info))
        })
        .collect();
    Ok(results)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn classify_matches_classifier_softmax_and_decision_rules() {
        let scores = classify([2.0, 1.0, 0.0, -1.0]);
        let probabilities = scores.probabilities;
        assert!((probabilities[0] - 0.6439143).abs() < 1e-6);
        assert!((probabilities[1] - 0.2368828).abs() < 1e-6);
        assert!((probabilities[2] - 0.08714432).abs() < 1e-6);
        assert!((probabilities[3] - 0.0320586).abs() < 1e-6);
        assert_eq!(scores.horizontal_score, probabilities[0] + probabilities[2]);
        assert_eq!(scores.vertical_score, probabilities[1] + probabilities[3]);
        assert_eq!(scores.decision, "Horizontal");
    }

    #[test]
    fn classify_review_when_dominant_score_below_threshold() {
        let scores = classify([0.0, 0.0, 0.0, 0.0]);
        assert_eq!(scores.decision, "Review");
        assert_eq!(scores.confidence, 0.5);
    }

    #[test]
    fn frame_rejects_bad_length_offset_and_non_finite_values() {
        let mut bytes = vec![0u8; FRAME_BYTES];
        let mut item = OnnxItemRequest {
            index: 0,
            offset_bytes: 0,
            length_bytes: FRAME_BYTES,
        };
        assert_eq!(frame(&item, &bytes).unwrap().len(), VALUES);
        item.length_bytes -= 4;
        assert!(frame(&item, &bytes).is_err());
        item.length_bytes = FRAME_BYTES;
        item.offset_bytes = 4;
        assert!(frame(&item, &bytes).is_err());
        item.offset_bytes = 0;
        bytes[..4].copy_from_slice(&f32::NAN.to_le_bytes());
        assert!(frame(&item, &bytes).is_err());
    }
}
