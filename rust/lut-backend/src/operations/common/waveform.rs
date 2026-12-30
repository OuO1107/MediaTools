use crate::{Cancellation, ProcessingError, media};
use serde::Deserialize;
use serde_json::{Value, json};
use std::io::Read;
use std::path::Path;
use std::time::Duration;

#[derive(Deserialize)]
struct Request {
    ffmpeg: String,
    source: String,
    start: String,
    duration: String,
    samples: u64,
}

fn peaks(mut input: impl Read, expected: u64) -> Result<Vec<f64>, ProcessingError> {
    let mut peaks = vec![0.0_f64; 256];
    let mut index = 0_u64;
    let mut buffer = [0_u8; 8192];
    let mut carried = 0;
    loop {
        let n = input
            .read(&mut buffer[carried..])
            .map_err(|e| e.to_string())?;
        if n == 0 {
            break;
        }
        let length = carried + n;
        for pair in buffer[..length].chunks_exact(2) {
            let sample = i16::from_le_bytes([pair[0], pair[1]]);
            let bucket = (index * 256 / expected.max(1)).min(255) as usize;
            peaks[bucket] = peaks[bucket].max((f64::from(sample) / 32768.0).abs());
            index += 1;
        }
        carried = length % 2;
        if carried != 0 {
            buffer[0] = buffer[length - 1];
        }
    }
    if index == 0 {
        peaks.clear();
    }
    Ok(peaks)
}

pub(super) fn read(
    payload: Value,
    _: &[u8],
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: Request = serde_json::from_value(payload).map_err(|e| e.to_string())?;
    if !Path::new(&request.ffmpeg).is_file() || !Path::new(&request.source).is_file() {
        return Ok(json!({"peaks":[]}));
    }
    let args = [
        "-hide_banner",
        "-loglevel",
        "error",
        "-nostdin",
        "-ss",
        &request.start,
        "-i",
        &request.source,
        "-t",
        &request.duration,
        "-vn",
        "-ac",
        "1",
        "-ar",
        "8000",
        "-f",
        "s16le",
        "pipe:1",
    ]
    .map(str::to_owned);
    let (status, samples, _) = media::run_tool_streaming(
        &request.ffmpeg,
        &args,
        None,
        Duration::from_secs(15),
        cancel,
        |reader| peaks(reader, request.samples),
    )?;
    if status.success() {
        Ok(json!({"peaks":samples}))
    } else {
        Ok(json!({"peaks":[]}))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn handles_split_samples_and_clamps_overrun_to_last_bucket() {
        let bytes = (&[0_u8][..]).chain(&[128, 0, 64, 0, 32, 7][..]);
        let values = peaks(bytes, 2).unwrap();
        assert_eq!((values[0], values[128], values[255]), (1.0, 0.5, 0.25));
        assert!(peaks(&[0_u8][..], 1).unwrap().is_empty());
    }
}
