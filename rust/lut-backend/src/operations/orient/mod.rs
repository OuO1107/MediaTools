//! 方向整理服务：容器头探测、旋转标记、硬件解码/GPU 策略、结果缓存、
//! 三帧裁决、文件安全规则与准确模式逐项判定。

mod cache;
mod policy;
mod probe;
mod rotation;
mod safety;

use crate::{Cancellation, Handler, ProcessingError};
use serde::Deserialize;
use serde_json::Value;

pub(crate) const OPERATIONS: &[(&str, Handler)] = &[
    ("orient.container.can_probe", probe::can_probe),
    ("orient.container.probe", probe::container_probe),
    ("orient.matrix.orthogonal", probe::matrix_orthogonal),
    ("orient.rotation.prepare", rotation::prepare),
    ("orient.rotation.prepare_exact", rotation::prepare_exact),
    ("orient.rotation.read", rotation::read),
    ("orient.rotation.identities", rotation::identities),
    ("orient.rotation.apply", rotation::apply),
    ("orient.gpu.policy", policy::gpu_policy),
    ("orient.hardware_decode.supported", policy::hardware_decode_supported),
    ("orient.policy.decoder_threads", policy::decoder_threads),
    ("orient.decide.first", policy::decide_first),
    ("orient.decide.vote", policy::decide_vote),
    ("orient.result.unavailable", policy::unavailable_result),
    ("orient.cache.open", cache::open),
    ("orient.cache.load", cache::load),
    ("orient.cache.try_get", cache::try_get),
    ("orient.cache.put", cache::put),
    ("orient.cache.snapshot", cache::snapshot),
    ("orient.cache.mark_dirty", cache::mark_dirty),
    ("orient.cache.clear", cache::clear),
    ("orient.cache.destroy", cache::destroy),
    ("orient.cache.model_stamp", cache::model_stamp),
    ("orient.safety.rename_identity", safety::rename_identity),
    ("orient.safety.validate_independent", safety::validate_independent),
    ("orient.safety.validate_removal", safety::validate_removal),
    ("orient.safety.prepare_decision", safety::prepare_decision),
    ("orient.safety.isolated_resource", safety::isolated_resource),
];

pub(crate) fn parse<T: for<'de> Deserialize<'de>>(
    payload: Value,
    label: &str,
) -> Result<T, ProcessingError> {
    serde_json::from_value(payload)
        .map_err(|error| ProcessingError::Failure(format!("{label} 请求格式无效：{error}")))
}

pub(crate) fn check_cancel(cancel: &Cancellation) -> Result<(), ProcessingError> {
    cancel.check()
}

/// 与宿主 System.Text.Json 的 byte[] 表示保持一致：JSON 字符串使用标准 Base64。
pub(crate) mod base64_bytes {
    use serde::{Deserializer, Serializer, de::Error as _};

    const TABLE: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

    fn encode(bytes: &[u8]) -> String {
        let mut output = String::with_capacity(bytes.len().div_ceil(3) * 4);
        for chunk in bytes.chunks(3) {
            let b0 = chunk[0];
            let b1 = *chunk.get(1).unwrap_or(&0);
            let b2 = *chunk.get(2).unwrap_or(&0);
            output.push(TABLE[(b0 >> 2) as usize] as char);
            output.push(TABLE[(((b0 & 0x03) << 4) | (b1 >> 4)) as usize] as char);
            output.push(if chunk.len() > 1 { TABLE[(((b1 & 0x0f) << 2) | (b2 >> 6)) as usize] as char } else { '=' });
            output.push(if chunk.len() > 2 { TABLE[(b2 & 0x3f) as usize] as char } else { '=' });
        }
        output
    }

    fn decode(text: &str) -> Result<Vec<u8>, String> {
        let bytes: Vec<u8> = text.bytes().filter(|value| !value.is_ascii_whitespace()).collect();
        if bytes.len() % 4 != 0 {
            return Err("Base64 长度无效。".to_owned());
        }
        fn value(byte: u8) -> Option<u8> {
            match byte {
                b'A'..=b'Z' => Some(byte - b'A'),
                b'a'..=b'z' => Some(byte - b'a' + 26),
                b'0'..=b'9' => Some(byte - b'0' + 52),
                b'+' => Some(62),
                b'/' => Some(63),
                _ => None,
            }
        }
        let mut output = Vec::with_capacity(bytes.len() / 4 * 3);
        for chunk in bytes.chunks(4) {
            let c0 = value(chunk[0]).ok_or_else(|| "Base64 字符无效。".to_owned())?;
            let c1 = value(chunk[1]).ok_or_else(|| "Base64 字符无效。".to_owned())?;
            let c2 = if chunk[2] == b'=' { None } else { Some(value(chunk[2]).ok_or_else(|| "Base64 字符无效。".to_owned())?) };
            let c3 = if chunk[3] == b'=' { None } else { Some(value(chunk[3]).ok_or_else(|| "Base64 字符无效。".to_owned())?) };
            output.push((c0 << 2) | (c1 >> 4));
            if let Some(c2) = c2 {
                output.push((c1 << 4) | (c2 >> 2));
                if let Some(c3) = c3 {
                    output.push((c2 << 6) | c3);
                }
            }
        }
        Ok(output)
    }

    pub(crate) fn serialize<S: Serializer>(bytes: &[u8], serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_str(&encode(bytes))
    }

    pub(crate) fn deserialize<'de, D: Deserializer<'de>>(deserializer: D) -> Result<Vec<u8>, D::Error> {
        #[derive(serde::Deserialize)]
        #[serde(untagged)]
        enum Input {
            Text(String),
            Array(Vec<u8>),
        }
        match <Input as serde::Deserialize>::deserialize(deserializer)? {
            Input::Text(text) => decode(&text).map_err(D::Error::custom),
            Input::Array(bytes) => Ok(bytes),
        }
    }
}
