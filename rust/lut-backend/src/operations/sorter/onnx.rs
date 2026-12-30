//! 方向模型 ONNX Runtime 推理：DirectML 必须显式失败，禁止静默回退 CPU。
//! 进程内只保留一个 ORT 环境和按模型指纹缓存的会话，批次按请求顺序逐帧推理。

use crate::{Cancellation, ProcessingError};
use ort::{ep, session::Session, value::TensorRef};
use serde::Deserialize;
use serde_json::{json, Value};
use std::collections::HashMap;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::{Mutex, OnceLock};
use std::time::UNIX_EPOCH;
use windows::Win32::Graphics::Dxgi::{
    CreateDXGIFactory1, DXGI_ADAPTER_FLAG_SOFTWARE, IDXGIFactory1,
};

const CLASS_COUNT: usize = 4;
const VALUES: usize = 3 * 384 * 384;
const FRAME_BYTES: usize = VALUES * std::mem::size_of::<f32>();

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct OnnxBatchRequest {
    #[serde(default)]
    pub model_path: String,
    #[serde(default)]
    pub runtime_path: String,
    #[serde(default)]
    pub enable_direct_ml: bool,
    #[serde(default)]
    pub direct_ml_device_id: i32,
    pub items: Vec<OnnxItemRequest>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct OnnxItemRequest {
    pub index: usize,
    pub offset_bytes: usize,
    pub length_bytes: usize,
}

struct ResolvedFile {
    path: PathBuf,
    key: String,
    len: u64,
    modified_nanos: u128,
}

impl ResolvedFile {
    fn resolve(raw: &str, label: &str) -> Result<Self, ProcessingError> {
        if raw.trim().is_empty() {
            return Err(ProcessingError::Failure(format!("{label} 不能为空。")));
        }
        let path = Path::new(raw);
        if !path.is_absolute() {
            return Err(ProcessingError::Failure(format!("{label} 必须是绝对路径：{raw}")));
        }
        let metadata = fs::metadata(path)
            .map_err(|error| ProcessingError::Failure(format!("无法读取 {label} 元数据：{error}")))?;
        if !metadata.is_file() {
            return Err(ProcessingError::Failure(format!("{label} 不是文件：{raw}")));
        }
        let canonical = fs::canonicalize(path)
            .map_err(|error| ProcessingError::Failure(format!("无法解析 {label} 路径：{error}")))?;
        let key = canonical.to_string_lossy().to_ascii_lowercase();
        let modified_nanos = metadata
            .modified()
            .map_err(|error| ProcessingError::Failure(format!("无法读取 {label} 修改时间：{error}")))?
            .duration_since(UNIX_EPOCH)
            .map(|duration| duration.as_nanos())
            .unwrap_or(0);
        Ok(Self {
            path: PathBuf::from(raw),
            key,
            len: metadata.len(),
            modified_nanos,
        })
    }
}

#[derive(Clone, PartialEq, Eq, Hash)]
struct SessionKey {
    model_key: String,
    model_len: u64,
    model_modified_nanos: u128,
    enable_direct_ml: bool,
    device_id: i32,
}

#[derive(Clone)]
struct SessionInfo {
    used_direct_ml: bool,
    adapter: String,
    device_id: i32,
    execution_provider: &'static str,
}

struct CachedSession {
    session: Session,
    info: SessionInfo,
}

struct RuntimeState {
    runtime_key: String,
    // 会话先于环境释放，保证 ORT 对象生命周期由内向外。
    sessions: HashMap<SessionKey, CachedSession>,
    environment: ort::environment::Environment,
}

struct EngineState {
    loaded_runtime_key: Option<String>,
    runtime: Option<RuntimeState>,
}

static ENGINE: OnceLock<Mutex<EngineState>> = OnceLock::new();

fn engine() -> &'static Mutex<EngineState> {
    ENGINE.get_or_init(|| {
        Mutex::new(EngineState {
            loaded_runtime_key: None,
            runtime: None,
        })
    })
}

fn ensure_runtime<'a>(
    state: &'a mut EngineState,
    runtime: &ResolvedFile,
) -> Result<&'a mut RuntimeState, ProcessingError> {
    let needs_init = match state.runtime.as_ref() {
        Some(existing) => {
            if existing.runtime_key != runtime.key {
                return Err(ProcessingError::Failure(
                    "ONNX Runtime 路径与已初始化的运行库不一致，不能在同一进程切换运行库。".to_owned(),
                ));
            }
            false
        }
        None => true,
    };
    if needs_init {
        if let Some(loaded_key) = state.loaded_runtime_key.as_ref() {
            if loaded_key != &runtime.key {
                return Err(ProcessingError::Failure(
                    "ONNX Runtime 运行库已加载，不能切换到其他 runtimePath。".to_owned(),
                ));
            }
        }
        let builder = ort::init_from(&runtime.path).map_err(|error| {
            ProcessingError::Failure(format!("加载 ONNX Runtime 失败（{}）：{error}", runtime.path.display()))
        })?;
        state.loaded_runtime_key = Some(runtime.key.clone());
        let environment = builder
            .with_name("MediaTools Rust Backend ONNX Runtime")
            .build()
            .map_err(|error| ProcessingError::Failure(format!("初始化 ONNX Runtime 环境失败：{error}")))?;
        state.runtime = Some(RuntimeState {
            runtime_key: runtime.key.clone(),
            sessions: HashMap::new(),
            environment,
        });
    }
    Ok(state.runtime.as_mut().expect("ONNX Runtime 环境已初始化"))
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
            ProcessingError::Failure(format!("读取 DirectML 适配器 {device_id} 信息失败：{error}"))
        })?
    };
    if description.Flags & DXGI_ADAPTER_FLAG_SOFTWARE.0 as u32 != 0 {
        return Err(ProcessingError::Failure(format!(
            "DirectML 适配器 {device_id} 是软件设备，不能用于硬件推理。"
        )));
    }
    let name = description.Description.split(|c| *c == 0).next().unwrap_or(&[]);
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
) -> Result<Session, Box<dyn std::error::Error>> {
    let mut builder = Session::builder(environment)?
        .with_memory_pattern(false)?
        .with_parallel_execution(false)?
        .with_dimension_override("batch_size", 1)?;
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
) -> Result<CachedSession, ProcessingError> {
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
    let session = commit_session(environment, model_path, enable_direct_ml, device_id).map_err(|error| {
        if enable_direct_ml {
            ProcessingError::Failure(format!(
                "创建 DirectML ONNX 推理会话失败（已禁用 CPU 回退）：{error}"
            ))
        } else {
            ProcessingError::Failure(format!("创建 CPU ONNX 推理会话失败：{error}"))
        }
    })?;
    Ok(CachedSession { session, info })
}

struct Scores {
    logits: [f32; CLASS_COUNT],
    probabilities: [f32; CLASS_COUNT],
    horizontal_score: f32,
    vertical_score: f32,
    decision: &'static str,
    confidence: f64,
}

fn classify(logits: [f32; CLASS_COUNT]) -> Scores {
    // 对齐 OnnxOrientationClassifier：单精度作差，双精度 exp/求和，概率再转为单精度。
    let max = logits.into_iter().fold(f32::NEG_INFINITY, f32::max);
    let weights = logits.map(|value| f64::from(value - max).exp());
    let total: f64 = weights.iter().sum();
    let probabilities = weights.map(|value| (value / total) as f32);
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
        return Err(ProcessingError::Failure("方向模型输出包含非有限数值。".to_owned()));
    }
    let mut logits = [0.0f32; CLASS_COUNT];
    logits.copy_from_slice(data);
    let scores = classify(logits);
    if !scores.probabilities.iter().all(|value| value.is_finite())
        || !scores.horizontal_score.is_finite()
        || !scores.vertical_score.is_finite()
        || !scores.confidence.is_finite()
    {
        return Err(ProcessingError::Failure("方向模型概率结果包含非有限数值。".to_owned()));
    }
    Ok(scores)
}

fn validate_items(items: &[OnnxItemRequest], binary: &[u8]) -> Result<(), ProcessingError> {
    for (position, item) in items.iter().enumerate() {
        if item.index != position {
            return Err(ProcessingError::Failure(format!(
                "批次 index 必须从 0 连续递增：位置 {position}，实际 {}",
                item.index
            )));
        }
        if item.length_bytes != FRAME_BYTES {
            return Err(ProcessingError::Failure(format!(
                "批次项 {position} 的 lengthBytes 必须为 {FRAME_BYTES}，实际为 {}。",
                item.length_bytes
            )));
        }
        let end = item.offset_bytes.checked_add(item.length_bytes).ok_or_else(|| {
            ProcessingError::Failure(format!("批次项 {position} 的二进制偏移越界。"))
        })?;
        if end > binary.len() {
            return Err(ProcessingError::Failure(format!(
                "批次项 {position} 的二进制范围 [{}..{end}) 超出 binaryData 长度 {}。",
                item.offset_bytes,
                binary.len()
            )));
        }
        for chunk in binary[item.offset_bytes..end].chunks_exact(4) {
            let value = f32::from_le_bytes([chunk[0], chunk[1], chunk[2], chunk[3]]);
            if !value.is_finite() {
                return Err(ProcessingError::Failure(format!(
                    "批次项 {position} 的输入数据包含非有限数值。"
                )));
            }
        }
    }
    Ok(())
}

fn decode_frame(bytes: &[u8], output: &mut [f32]) {
    for (target, chunk) in output.iter_mut().zip(bytes.chunks_exact(4)) {
        *target = f32::from_le_bytes([chunk[0], chunk[1], chunk[2], chunk[3]]);
    }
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
    if request.items.is_empty() {
        return Ok(Vec::new());
    }
    validate_items(&request.items, binary)?;

    let model = ResolvedFile::resolve(&request.model_path, "modelPath")?;
    let runtime = ResolvedFile::resolve(&request.runtime_path, "runtimePath")?;
    let device_id = if request.enable_direct_ml {
        if request.direct_ml_device_id < 0 {
            return Err(ProcessingError::Failure(format!(
                "启用 DirectML 时 directMlDeviceId 必须为非负整数，实际为 {}。",
                request.direct_ml_device_id
            )));
        }
        request.direct_ml_device_id
    } else {
        -1
    };
    let key = SessionKey {
        model_key: model.key.clone(),
        model_len: model.len,
        model_modified_nanos: model.modified_nanos,
        enable_direct_ml: request.enable_direct_ml,
        device_id,
    };

    let mut state = engine()
        .lock()
        .map_err(|_| ProcessingError::Failure("ONNX 推理会话锁已损坏。".to_owned()))?;
    let runtime_state = ensure_runtime(&mut state, &runtime)?;
    if !runtime_state.sessions.contains_key(&key) {
        let created = create_session(
            &runtime_state.environment,
            &model.path,
            request.enable_direct_ml,
            device_id,
        )?;
        // 模型或执行模式变化后淘汰同一模型的旧会话，避免缓存无限增长。
        runtime_state
            .sessions
            .retain(|existing, _| existing.model_key != key.model_key);
        runtime_state.sessions.insert(key.clone(), created);
    }

    let mut values = vec![0.0f32; VALUES];
    let mut results = Vec::with_capacity(request.items.len());
    for item in &request.items {
        if let Err(error) = cancel.check() {
            results.push(Err(error));
            continue;
        }
        let cached = runtime_state
            .sessions
            .get_mut(&key)
            .expect("ONNX 推理会话已创建");
        let end = item.offset_bytes + FRAME_BYTES;
        decode_frame(&binary[item.offset_bytes..end], &mut values);
        let result = predict(&mut cached.session, &values)
            .map(|scores| prediction_value(scores, &cached.info));
        results.push(result);
    }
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
    fn validate_items_rejects_bad_length_offset_and_non_finite_values() {
        let valid = FrameValidator::new();
        let item = OnnxItemRequest {
            index: 0,
            offset_bytes: 0,
            length_bytes: FRAME_BYTES,
        };
        assert!(validate_items(std::slice::from_ref(&item), &valid.bytes).is_ok());

        let bad_length = OnnxItemRequest {
            length_bytes: FRAME_BYTES - 4,
            ..item
        };
        assert!(validate_items(&[bad_length], &valid.bytes).is_err());

        let bad_offset = OnnxItemRequest {
            offset_bytes: 4,
            ..item
        };
        assert!(validate_items(&[bad_offset], &valid.bytes).is_err());

        let mut non_finite = valid.bytes.clone();
        non_finite[0..4].copy_from_slice(&f32::NAN.to_le_bytes());
        assert!(validate_items(&[item], &non_finite).is_err());
    }

    struct FrameValidator {
        bytes: Vec<u8>,
    }

    impl FrameValidator {
        fn new() -> Self {
            let mut bytes = vec![0u8; FRAME_BYTES];
            bytes[0..4].copy_from_slice(&1.5f32.to_le_bytes());
            bytes[FRAME_BYTES - 4..FRAME_BYTES].copy_from_slice(&(-2.5f32).to_le_bytes());
            Self { bytes }
        }
    }
}
