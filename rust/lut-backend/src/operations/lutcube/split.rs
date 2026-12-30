use super::*;
use serde_json::{Map, Value, json};

fn perr(e: OpError) -> ProcessingError {
    ProcessingError::Failure(format!("{}|{}|{}", e.code, e.param, e.message))
}

fn failure_arg_param(param: &str, message: impl Into<String>) -> ProcessingError {
    ProcessingError::Failure(format!("A|{param}|{}", message.into()))
}

fn failure_range(param: &str, message: impl Into<String>) -> ProcessingError {
    ProcessingError::Failure(format!("AO|{param}|{}", message.into()))
}

pub(crate) fn mode_label(mode: &str) -> Result<&'static str, ProcessingError> {
    match mode {
        "color" => Ok("只保留颜色"),
        "light" => Ok("只保留光影"),
        "original" => Ok("原 LUT 效果"),
        "rebuild" => Ok("颜色 + 光影重组"),
        _ => Err(failure_arg_param("", "未知 LUT 模式。")),
    }
}

pub(crate) fn op_mode_label(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    let p = payload_obj(payload).map_err(perr)?;
    let mode = opt_str(p, "mode").unwrap_or("");
    let label = mode_label(mode)?;
    Ok(json!({"label": label}))
}

fn validate_options_no_source(options: &Map<String, Value>) -> Result<(), ProcessingError> {
    let target = options.get("targetSize").and_then(Value::as_i64);
    let interpolation = options.get("interpolation").and_then(Value::as_i64).unwrap_or(0);
    let decimals = options.get("decimalPlaces").and_then(Value::as_i64).unwrap_or(9);
    if let Some(t) = target {
        if t < 2 || t > 256 {
            return Err(failure_range("options", format!("目标网格尺寸 {t} 超出合法范围（2~256）。")));
        }
    }
    if !matches!(interpolation, 0 | 1 | 2) {
        return Err(failure_range("options", "不支持的 LUT 插值方式。"));
    }
    if decimals != 6 && decimals != 9 && decimals != 15 {
        return Err(failure_range("options", "小数精度仅支持 6、9 或 15 位。"));
    }
    Ok(())
}

pub(crate) fn op_validate(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    let p = payload_obj(payload).map_err(perr)?;
    let action = opt_str(p, "action").unwrap_or("");
    let mode = opt_str(p, "mode").unwrap_or("color");
    let color = opt_i64(p, "colorStrength").unwrap_or(100);
    let light = opt_i64(p, "lightStrength").unwrap_or(100);
    let protect = opt_i64(p, "protect").unwrap_or(0);
    let input = opt_str(p, "inputPath").unwrap_or("");
    let output = opt_str(p, "outputPath").unwrap_or("");
    let image = opt_str(p, "imagePath").unwrap_or("");
    if !matches!(action, "inspect" | "export" | "preview") {
        return Err(failure_arg_param("", "未知 LUT 操作。"));
    }
    if !matches!(mode, "color" | "light" | "original" | "rebuild" | "all") {
        return Err(failure_arg_param("", "未知 LUT 模式。"));
    }
    if mode == "all" && action == "preview" {
        return Err(failure_arg_param("", "全部模式仅用于导出，预览请选择单一模式。"));
    }
    if !(0..=200).contains(&color) || !(0..=200).contains(&light) || !(0..=100).contains(&protect) {
        return Err(failure_arg_param("", "LUT 参数超出范围。"));
    }
    if input.trim().is_empty() {
        return Err(failure_arg_param("", "请先选择 .cube LUT。"));
    }
    if action != "inspect" && output.trim().is_empty() {
        return Err(failure_arg_param("", "请选择输出路径。"));
    }
    if action == "preview" && image.trim().is_empty() {
        return Err(failure_arg_param("", "请选择参考图片。"));
    }
    if let Some(options) = p.get("options").and_then(Value::as_object) {
        validate_options_no_source(options)?;
    }
    Ok(json!({}))
}

pub(crate) fn suggested_file_name(
    input: &str,
    mode: &str,
    color: i64,
    light: i64,
    protect: i64,
    target_size: Option<i64>,
    source_size: Option<i64>,
) -> String {
    let size_suffix = match target_size {
        Some(ts) if source_size.is_none() || source_size != Some(ts) => format!("_{ts}"),
        _ => String::new(),
    };
    format!(
        "{}_{}_C{:03}_L{:03}_P{:03}{}.cube",
        file_stem(input),
        mode,
        color,
        light,
        protect,
        size_suffix
    )
}

pub(crate) fn op_suggested_file_name(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    let p = payload_obj(payload).map_err(perr)?;
    let input = opt_str(p, "input").unwrap_or("");
    let mode = opt_str(p, "mode").unwrap_or("color");
    let color = opt_i64(p, "color").unwrap_or(100);
    let light = opt_i64(p, "light").unwrap_or(100);
    let protect = opt_i64(p, "protect").unwrap_or(0);
    let target = opt_i64(p, "targetSize");
    let source = opt_i64(p, "sourceSize");
    Ok(json!({"name": suggested_file_name(input, mode, color, light, protect, target, source)}))
}

pub(crate) fn quote_argument(value: &str) -> Result<String, ProcessingError> {
    if value.contains(['\0', '\r', '\n']) {
        return Err(failure_arg_param("", "路径含无效控制字符。"));
    }
    let mut quoted = String::from("\"");
    let mut slashes = 0usize;
    for ch in value.chars() {
        if ch == '\\' {
            slashes += 1;
            continue;
        }
        let count = if ch == '"' { slashes * 2 + 1 } else { slashes };
        for _ in 0..count {
            quoted.push('\\');
        }
        quoted.push(ch);
        slashes = 0;
    }
    for _ in 0..slashes * 2 {
        quoted.push('\\');
    }
    quoted.push('"');
    Ok(quoted)
}

pub(crate) fn op_quote(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    let p = payload_obj(payload).map_err(perr)?;
    let value = opt_str(p, "value").unwrap_or("");
    Ok(json!({"quoted": quote_argument(value)?}))
}

pub(crate) fn op_title(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    let p = payload_obj(payload).map_err(perr)?;
    let mode = opt_str(p, "mode").unwrap_or("color");
    let label = mode_label(mode)?;
    let color = opt_i64(p, "color").unwrap_or(100);
    let light = opt_i64(p, "light").unwrap_or(100);
    let protect = opt_i64(p, "protect").unwrap_or(0);
    let source_title = opt_str(p, "sourceTitle").unwrap_or("");
    let base = if source_title.is_empty() { "Separated LUT" } else { source_title };
    let title = format!("{label} C{color} L{light} P{protect} - {base}");
    Ok(json!({"title": title}))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn quote_escapes_quotes_and_trailing_backslashes() {
        assert_eq!(quote_argument(r#"C:\a b"q".mp4"#).unwrap(), r#""C:\a b\"q\".mp4""#);
        assert_eq!(quote_argument(r"C:\dir\").unwrap(), r#""C:\dir\\""#);
        assert!(quote_argument("bad\npath").is_err());
    }

    #[test]
    fn suggested_names() {
        assert_eq!(suggested_file_name("C:\\x\\a.cube", "color", 100, 100, 0, None, None), "a_color_C100_L100_P000.cube");
    }
}
