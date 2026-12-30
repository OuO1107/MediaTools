use super::*;
use serde_json::{Value, json};
use std::fs;
use std::path::Path;

pub(crate) struct CubeData {
    pub size: usize,
    pub values: Vec<f64>,
    pub title: String,
    pub domain_min: [f64; 3],
    pub domain_max: [f64; 3],
}

fn read_lines(path: &str) -> OpResult<Vec<String>> {
    let bytes = fs::read(path).map_err(|e| {
        if e.kind() == std::io::ErrorKind::NotFound {
            OpError { code: "NF", param: String::new(), message: format!("Could not find file '{path}'.") }
        } else {
            OpError::io(e)
        }
    })?;
    let text = String::from_utf8_lossy(&bytes);
    let text = text.strip_prefix('\u{feff}').unwrap_or(&text);
    let mut lines = Vec::new();
    let mut current = String::new();
    let mut chars = text.chars().peekable();
    while let Some(c) = chars.next() {
        if c == '\r' {
            if chars.peek() == Some(&'\n') {
                chars.next();
            }
            lines.push(std::mem::take(&mut current));
        } else if c == '\n' {
            lines.push(std::mem::take(&mut current));
        } else {
            current.push(c);
        }
    }
    if !current.is_empty() {
        lines.push(current);
    }
    Ok(lines)
}

fn try_double(text: &str, require_float_finite: bool) -> Option<f64> {
    let v = text.parse::<f64>().ok()?;
    if !v.is_finite() {
        return None;
    }
    if require_float_finite && !(v as f32).is_finite() {
        return None;
    }
    Some(v)
}

fn is_sample_start(line: &str) -> bool {
    match line.chars().next() {
        Some(c) => c.is_ascii_digit() || c == '-' || c == '+' || c == '.',
        None => false,
    }
}

pub(crate) fn parse_cube(
    path: &str,
    require_float_finite: bool,
    cancel: &Cancellation,
) -> Result<CubeData, ProcessingError> {
    if path.trim().is_empty() {
        return Err(ProcessingError::Failure("A|path|CUBE 路径为空。".to_string()));
    }
    cancel.check()?;
    let lines = match read_lines(path) {
        Ok(lines) => lines,
        Err(e) => return Err(ProcessingError::Failure(format!("{}|{}|{}", e.code, e.param, e.message))),
    };
    let mut size: usize = 0;
    let mut number: usize = 0;
    let mut has_minimum = false;
    let mut has_maximum = false;
    let mut has_title = false;
    let mut title = String::new();
    let mut minimum = [0.0f64; 3];
    let mut maximum = [1.0f64; 3];
    let mut values: Vec<f64> = Vec::new();

    let err = |number: usize, reason: &str| -> ProcessingError {
        ProcessingError::Failure(format!("ID||CUBE 第 {} 行：{reason}", number.max(1)))
    };
    let parse_domain = |parts: &[&str], require_float_finite: bool| -> Result<[f64; 3], ()> {
        if parts.len() != 4 {
            return Err(());
        }
        let x = try_double(parts[1], require_float_finite).ok_or(())?;
        let y = try_double(parts[2], require_float_finite).ok_or(())?;
        let z = try_double(parts[3], require_float_finite).ok_or(())?;
        Ok([x, y, z])
    };

    for source in &lines {
        number += 1;
        if number & 1023 == 0 {
            cancel.check()?;
        }
        let mut line = source.trim().to_string();
        if line.is_empty() || line.starts_with('#') {
            continue;
        }
        let last_quote = line.rfind('"').map(|i| i as isize).unwrap_or(-1);
        let search_from = (last_quote + 1) as usize;
        if search_from <= line.len() {
            if let Some(rel) = line[search_from..].find('#') {
                let cut = search_from + rel;
                line = line[..cut].trim_end().to_string();
            }
        }
        if size != 0 && !line.is_empty() && is_sample_start(&line) {
            if values.len() / 3 >= size * size * size {
                return Err(err(number, "采样点多于声明的网格尺寸。"));
            }
            let parts: Vec<&str> = line.split_whitespace().collect();
            if parts.len() != 3 {
                return Err(err(number, "采样点应含三个有限数值。"));
            }
            let r = try_double(parts[0], require_float_finite).ok_or_else(|| err(number, "采样点应含三个有限数值。"))?;
            let g = try_double(parts[1], require_float_finite).ok_or_else(|| err(number, "采样点应含三个有限数值。"))?;
            let b = try_double(parts[2], require_float_finite).ok_or_else(|| err(number, "采样点应含三个有限数值。"))?;
            values.extend_from_slice(&[r, g, b]);
            continue;
        }
        let parts: Vec<&str> = line.split_whitespace().collect();
        if parts.is_empty() {
            continue;
        }
        let first = parts[0];
        if first.eq_ignore_ascii_case("TITLE") {
            if has_title || !values.is_empty() || parts.len() < 2 {
                return Err(err(number, "TITLE 无效或重复。"));
            }
            let raw_title = if line.len() >= 5 { line[5..].trim() } else { "" };
            if raw_title.starts_with('"') && (raw_title.chars().count() < 2 || !raw_title.ends_with('"')) {
                return Err(err(number, "TITLE 缺少结束引号。"));
            }
            title = raw_title.trim_matches('"').to_string();
            has_title = true;
        } else if first.eq_ignore_ascii_case("LUT_3D_SIZE") {
            let parsed = if parts.len() == 2 { parts[1].parse::<i64>().ok() } else { None };
            match parsed {
                Some(v) if size == 0 && (2..=256).contains(&v) => size = v as usize,
                _ => return Err(err(number, "LUT_3D_SIZE 必须且只能指定一次，取值为 2 至 256 的整数。")),
            }
        } else if first.eq_ignore_ascii_case("DOMAIN_MIN") {
            if has_minimum || !values.is_empty() {
                return Err(err(number, "DOMAIN_MIN 重复或位于采样点之后。"));
            }
            let parsed = parse_domain(&parts, require_float_finite)
                .map_err(|_| err(number, "定义域应含三个有限数值。"))?;
            minimum = parsed;
            has_minimum = true;
        } else if first.eq_ignore_ascii_case("DOMAIN_MAX") {
            if has_maximum || !values.is_empty() {
                return Err(err(number, "DOMAIN_MAX 重复或位于采样点之后。"));
            }
            let parsed = parse_domain(&parts, require_float_finite)
                .map_err(|_| err(number, "定义域应含三个有限数值。"))?;
            maximum = parsed;
            has_maximum = true;
        } else {
            if size == 0 {
                return Err(err(number, "缺少 LUT_3D_SIZE 或包含不支持的头字段。"));
            }
            if values.len() / 3 >= size * size * size {
                return Err(err(number, "采样点多于声明的网格尺寸。"));
            }
            if parts.len() != 3 {
                return Err(err(number, "采样点应含三个有限数值。"));
            }
            let r = try_double(parts[0], require_float_finite).ok_or_else(|| err(number, "采样点应含三个有限数值。"))?;
            let g = try_double(parts[1], require_float_finite).ok_or_else(|| err(number, "采样点应含三个有限数值。"))?;
            let b = try_double(parts[2], require_float_finite).ok_or_else(|| err(number, "采样点应含三个有限数值。"))?;
            values.extend_from_slice(&[r, g, b]);
        }
        if values.is_empty() && has_minimum && has_maximum && !validate_domain_double(minimum, maximum, require_float_finite) {
            return Err(err(number, "CUBE 定义域无效。"));
        }
    }
    cancel.check()?;
    if size == 0 || values.len() / 3 != size * size * size {
        return Err(err(number, "网格尺寸或采样点数无效。"));
    }
    if !validate_domain_double(minimum, maximum, require_float_finite) {
        return Err(err(number, "CUBE 定义域无效。"));
    }
    Ok(CubeData { size, values, title, domain_min: minimum, domain_max: maximum })
}

pub(crate) fn op_load(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    let p = payload_obj(payload).map_err(|e| ProcessingError::Failure(format!("{}|{}|{}", e.code, e.param, e.message)))?;
    let path = req_str(p, "path").map_err(|e| ProcessingError::Failure(format!("{}|{}|{}", e.code, e.param, e.message)))?;
    let require_float = opt_bool(p, "requireFloatFinite", false);
    let cube = parse_cube(path, require_float, cancel)?;
    Ok(json!({
        "size": cube.size,
        "title": cube.title,
        "domainMin": cube.domain_min,
        "domainMax": cube.domain_max,
        "valuesBase64": f64s_to_b64(&cube.values),
    }))
}

pub(crate) fn op_try_read_grid_size(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    let p = payload_obj(payload).map_err(|e| ProcessingError::Failure(format!("{}|{}|{}", e.code, e.param, e.message)))?;
    let path = opt_str(p, "path").unwrap_or("");
    if path.trim().is_empty() || !Path::new(path).exists() {
        return Ok(json!({"ok": false, "size": 0}));
    }
    let _ = cancel;
    let result = (|| -> Option<usize> {
        let lines = read_lines(path).ok()?;
        let mut scanned = 0usize;
        for source in lines {
            scanned += 1;
            if scanned > 2048 {
                return None;
            }
            let mut line = source.trim().to_string();
            if line.is_empty() || line.starts_with('#') {
                continue;
            }
            let last_quote = line.rfind('"').map(|i| i as isize).unwrap_or(-1);
            let search_from = (last_quote + 1) as usize;
            if search_from <= line.len() {
                if let Some(rel) = line[search_from..].find('#') {
                    let cut = search_from + rel;
                    line = line[..cut].trim_end().to_string();
                }
            }
            if line.is_empty() {
                continue;
            }
            if is_sample_start(&line) {
                return None;
            }
            let parts: Vec<&str> = line.split_whitespace().collect();
            if parts.len() == 2 && parts[0].eq_ignore_ascii_case("LUT_3D_SIZE") {
                return parts[1].parse::<i64>().ok().filter(|v| (2..=256).contains(v)).map(|v| v as usize);
            }
        }
        None
    })();
    match result {
        Some(size) => Ok(json!({"ok": true, "size": size})),
        None => Ok(json!({"ok": false, "size": 0})),
    }
}

pub(crate) fn op_valid_domain(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    wrap((|| {
        let p = payload_obj(payload)?;
        let min = req_f64_array::<3>(p, "min")?;
        let max = req_f64_array::<3>(p, "max")?;
        let require_float = opt_bool(p, "requireFloatFinite", false);
        let vector_mode = opt_bool(p, "vectorMode", false);
        let valid = if vector_mode {
            let minf = [min[0] as f32, min[1] as f32, min[2] as f32];
            let maxf = [max[0] as f32, max[1] as f32, max[2] as f32];
            validate_domain_vector(minf, maxf)
        } else {
            validate_domain_double(min, max, require_float)
        };
        Ok(json!({"valid": valid}))
    })())
}

// ---- 内置 LUT ----

const ID_REC709: &str = "sony-slog3-rec709";
const ID_LC709: &str = "sony-slog3-lc709";
const FILE_REC709: &str = "BuiltIn_Sony_SLog3_SGamut3Cine_To_Rec709.cube";
const FILE_LC709: &str = "BuiltIn_Sony_SLog3_SGamut3Cine_To_LC709.cube";
const TITLE_REC709: &str = "Sony S-Log3 SGamut3.Cine to Rec.709";
const TITLE_LC709: &str = "Sony S-Log3 SGamut3.Cine to LC-709";

type Mat3 = [[f64; 3]; 3];

fn invert3x3(a: Mat3) -> Mat3 {
    let c00 = a[1][1] * a[2][2] - a[1][2] * a[2][1];
    let c01 = -(a[1][0] * a[2][2] - a[1][2] * a[2][0]);
    let c02 = a[1][0] * a[2][1] - a[1][1] * a[2][0];
    let c10 = -(a[0][1] * a[2][2] - a[0][2] * a[2][1]);
    let c11 = a[0][0] * a[2][2] - a[0][2] * a[2][0];
    let c12 = -(a[0][0] * a[2][1] - a[0][1] * a[2][0]);
    let c20 = a[0][1] * a[1][2] - a[0][2] * a[1][1];
    let c21 = -(a[0][0] * a[1][2] - a[0][2] * a[1][0]);
    let c22 = a[0][0] * a[1][1] - a[0][1] * a[1][0];
    let det = a[0][0] * c00 + a[0][1] * c01 + a[0][2] * c02;
    [
        [c00 / det, c10 / det, c20 / det],
        [c01 / det, c11 / det, c21 / det],
        [c02 / det, c12 / det, c22 / det],
    ]
}

fn multiply3x3(a: Mat3, b: Mat3) -> Mat3 {
    let mut r = [[0.0f64; 3]; 3];
    for i in 0..3 {
        for j in 0..3 {
            r[i][j] = a[i][0] * b[0][j] + a[i][1] * b[1][j] + a[i][2] * b[2][j];
        }
    }
    r
}

fn rgb_to_xyz(rx: f64, ry: f64, gx: f64, gy: f64, bx: f64, by: f64, wx: f64, wy: f64) -> Mat3 {
    let m = [
        [rx / ry, gx / gy, bx / by],
        [1.0, 1.0, 1.0],
        [(1.0 - rx - ry) / ry, (1.0 - gx - gy) / gy, (1.0 - bx - by) / by],
    ];
    let inv = invert3x3(m);
    let xw = wx / wy;
    let yw = 1.0;
    let zw = (1.0 - wx - wy) / wy;
    let sr = inv[0][0] * xw + inv[0][1] * yw + inv[0][2] * zw;
    let sg = inv[1][0] * xw + inv[1][1] * yw + inv[1][2] * zw;
    let sb = inv[2][0] * xw + inv[2][1] * yw + inv[2][2] * zw;
    [
        [m[0][0] * sr, m[0][1] * sg, m[0][2] * sb],
        [m[1][0] * sr, m[1][1] * sg, m[1][2] * sb],
        [m[2][0] * sr, m[2][1] * sg, m[2][2] * sb],
    ]
}

fn gamut_matrix() -> Mat3 {
    let src = rgb_to_xyz(0.766, 0.275, 0.225, 0.800, 0.089, -0.087, 0.3127, 0.3290);
    let dst = rgb_to_xyz(0.640, 0.330, 0.300, 0.600, 0.150, 0.060, 0.3127, 0.3290);
    multiply3x3(invert3x3(dst), src)
}

fn slog3_to_linear(x: f64) -> f64 {
    let cv = x * 1023.0;
    if cv >= 171.2102946929 {
        10.0f64.powf((cv - 420.0) / 261.5) * 0.19 - 0.01
    } else {
        (cv - 95.0) * 0.01125 / (171.2102946929 - 95.0)
    }
}

fn tone_map(linear_y: f64, low_contrast: bool) -> f64 {
    if linear_y <= 0.0 {
        return 0.0;
    }
    let contrast = if low_contrast { 1.03 } else { 1.15 };
    let pivot = 0.18;
    let shaped = pivot * (linear_y / pivot).powf(contrast);
    let b = if low_contrast { 1.08 } else { 0.92 };
    let a = if low_contrast { 1.18 } else { 1.10 };
    let mut result = (a * shaped) / (shaped + b);
    let toe = if low_contrast { 0.002 } else { 0.004 };
    if linear_y < toe {
        result *= linear_y / toe;
    }
    result.clamp(0.0, 1.0)
}

fn linear_to_rec709(l: f64) -> f64 {
    let l = l.clamp(0.0, 1.0);
    if l < 0.018 {
        4.5 * l
    } else {
        1.099 * l.powf(0.45) - 0.099
    }
}

pub(crate) struct BuiltInCube {
    pub title: &'static str,
    pub file_name: &'static str,
    pub values: Vec<f32>,
}

pub(crate) fn build_slog3_cube(id: &str) -> BuiltInCube {
    let low_contrast = id.eq_ignore_ascii_case(ID_LC709);
    let title = if low_contrast { TITLE_LC709 } else { TITLE_REC709 };
    let file_name = if low_contrast { FILE_LC709 } else { FILE_REC709 };
    let size = 33usize;
    let m = gamut_matrix();
    let mut values = vec![0.0f32; size * size * size * 3];
    let denom = (size - 1) as f64;
    for b in 0..size {
        let in_b = slog3_to_linear(b as f64 / denom);
        for g in 0..size {
            let in_g = slog3_to_linear(g as f64 / denom);
            for r in 0..size {
                let in_r = slog3_to_linear(r as f64 / denom);
                let mut r709 = m[0][0] * in_r + m[0][1] * in_g + m[0][2] * in_b;
                let mut g709 = m[1][0] * in_r + m[1][1] * in_g + m[1][2] * in_b;
                let mut b709 = m[2][0] * in_r + m[2][1] * in_g + m[2][2] * in_b;
                let luma = (0.2126 * r709 + 0.7152 * g709 + 0.0722 * b709).max(0.0);
                let min_c = r709.min(g709.min(b709));
                if min_c < 0.0 && luma > 1e-6 {
                    let t = luma / (luma - min_c);
                    let blend = t.clamp(0.0, 1.0);
                    r709 = luma + (r709 - luma) * blend;
                    g709 = luma + (g709 - luma) * blend;
                    b709 = luma + (b709 - luma) * blend;
                }
                r709 = r709.max(0.0);
                g709 = g709.max(0.0);
                b709 = b709.max(0.0);
                let mapped_luma = tone_map(luma, low_contrast);
                let scale = if luma > 1e-7 { mapped_luma / luma } else { 0.0 };
                let mut mr = r709 * scale;
                let mut mg = g709 * scale;
                let mut mb = b709 * scale;
                let sat_factor = if low_contrast { 0.94 } else { 1.02 };
                let hl_desat = ((mapped_luma - 0.62) / 0.38).clamp(0.0, 1.0);
                let final_sat = sat_factor * (1.0 - 0.38 * hl_desat * hl_desat);
                mr = (mapped_luma + (mr - mapped_luma) * final_sat).clamp(0.0, 1.0);
                mg = (mapped_luma + (mg - mapped_luma) * final_sat).clamp(0.0, 1.0);
                mb = (mapped_luma + (mb - mapped_luma) * final_sat).clamp(0.0, 1.0);
                let idx = (b * size + g) * size + r;
                values[idx * 3] = linear_to_rec709(mr) as f32;
                values[idx * 3 + 1] = linear_to_rec709(mg) as f32;
                values[idx * 3 + 2] = linear_to_rec709(mb) as f32;
            }
        }
    }
    BuiltInCube { title, file_name, values }
}

pub(crate) fn op_builtin_build(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    wrap((|| {
        let p = payload_obj(payload)?;
        let id = opt_str(p, "id").unwrap_or(ID_REC709);
        let cube = build_slog3_cube(id);
        Ok(json!({
            "size": 33,
            "title": cube.title,
            "valuesBase64": f32s_to_b64(&cube.values),
        }))
    })())
}

fn combine_dir(dir: &str, name: &str) -> String {
    if dir.is_empty() {
        name.to_string()
    } else if dir.ends_with('/') || dir.ends_with('\\') {
        format!("{dir}{name}")
    } else {
        format!("{dir}\\{name}")
    }
}

fn publish_cube(id: &str, cache_directory: &str, cancel: &Cancellation) -> Result<String, ProcessingError> {
    let cube = build_slog3_cube(id);
    if let Err(e) = fs::create_dir_all(cache_directory) {
        return Err(ProcessingError::Failure(format!("{}||{}", OpError::io_code(&e), e)));
    }
    let path = combine_dir(cache_directory, cube.file_name);
    if Path::new(&path).exists() {
        match parse_cube(&path, true, cancel) {
            Ok(existing) if existing.size == 33 => return Ok(path),
            Ok(_) => {}
            Err(ProcessingError::Failure(msg)) if msg.starts_with("ID|") || msg.starts_with("F|") || msg.starts_with("NF|") => {}
            Err(e) => return Err(e),
        }
    }
    let temp = format!("{path}.{}.tmp", new_guid_n());
    let mut text = String::with_capacity(cube.values.len() / 3 * 30 + 256);
    text.push_str(&format!("TITLE \"{}\"\n", cube.title));
    text.push_str("LUT_3D_SIZE 33\n");
    text.push_str("DOMAIN_MIN 0.000000 0.000000 0.000000\n");
    text.push_str("DOMAIN_MAX 1.000000 1.000000 1.000000\n");
    for chunk in cube.values.chunks_exact(3) {
        text.push_str(&format!("{:.6} {:.6} {:.6}\n", chunk[0], chunk[1], chunk[2]));
    }
    let result = (|| -> Result<(), ProcessingError> {
        fs::write(&temp, text.as_bytes())
            .map_err(|e| ProcessingError::Failure(format!("{}||{}", OpError::io_code(&e), e)))?;
        match fs::rename(&temp, &path) {
            Ok(()) => Ok(()),
            Err(e) => {
                if Path::new(&path).exists() {
                    match parse_cube(&path, true, cancel) {
                        Ok(existing) if existing.size == 33 => Ok(()),
                        Err(ProcessingError::Failure(msg)) if msg.starts_with("ID|") || msg.starts_with("NF|") || msg.starts_with("F|") => {
                            Err(ProcessingError::Failure(format!("{}||{}", OpError::io_code(&e), e)))
                        }
                        Ok(_) => Err(ProcessingError::Failure(format!("{}||{}", OpError::io_code(&e), e))),
                        Err(inner) => Err(inner),
                    }
                } else {
                    Err(ProcessingError::Failure(format!("{}||{}", OpError::io_code(&e), e)))
                }
            }
        }
    })();
    if Path::new(&temp).exists() {
        if let Err(e) = fs::remove_file(&temp) {
            if e.kind() != std::io::ErrorKind::NotFound && result.is_ok() {
                // 清理失败静默（与 C# catch IOException 一致）。
            }
        }
    }
    result?;
    Ok(path)
}

pub(crate) fn op_builtin_ensure(payload: Value, _binary: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    let p = match payload_obj(payload) {
        Ok(p) => p,
        Err(e) => return Err(ProcessingError::Failure(format!("{}|{}|{}", e.code, e.param, e.message))),
    };
    let id = opt_str(p, "id").unwrap_or(ID_REC709);
    let cache_directory = opt_str(p, "cacheDirectory").unwrap_or("");
    let path = publish_cube(id, cache_directory, cancel)?;
    Ok(json!({"path": path}))
}

pub(crate) fn op_builtin_match(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    wrap((|| {
        let p = payload_obj(payload)?;
        let path = opt_str(p, "path").unwrap_or("");
        let cache_directory = opt_str(p, "cacheDirectory");
        if path.trim().is_empty() {
            return Ok(json!({"matched": false}));
        }
        let absolute = Path::new(path).is_absolute() && cache_directory.map(|c| !c.trim().is_empty()).unwrap_or(false);
        for (id, file_name) in [(ID_REC709, FILE_REC709), (ID_LC709, FILE_LC709)] {
            let alias = format!("builtin:{id}");
            let mut matched = eq_ignore_case(path, &alias);
            if !matched && absolute {
                let dir = cache_directory.unwrap();
                let combined = combine_dir(dir, file_name);
                matched = eq_ignore_case(&full_path(path), &full_path(&combined));
            }
            if matched {
                return Ok(json!({"matched": true, "id": id}));
            }
        }
        Ok(json!({"matched": false}))
    })())
}

// ---- 单元测试 ----
#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn slog3_cube_shape_and_bounds() {
        let cube = build_slog3_cube(ID_REC709);
        assert_eq!(cube.values.len(), 33 * 33 * 33 * 3);
        assert!(cube.values.iter().all(|v| v.is_finite() && *v >= 0.0 && *v <= 1.0));
        let lc = build_slog3_cube(ID_LC709);
        let mid = (33 * 33 * 33 / 2) * 3;
        assert_ne!(cube.values[mid], lc.values[mid]);
    }

    #[test]
    fn domain_validation_matches_rules() {
        assert!(validate_domain_double([0.0, 0.0, 0.0], [1.0, 1.0, 1.0], true));
        assert!(!validate_domain_double([1.0, 0.0, 0.0], [0.0, 1.0, 1.0], false));
        assert!(!validate_domain_double([0.0, 0.0, 0.0], [f64::INFINITY, 1.0, 1.0], false));
    }
}
