#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SettingsErrorCode {
    Argument,
    InvalidData,
    Json,
    Io,
    Unauthorized,
    NotFound,
    NotSupported,
}

/// 拆分后端 `settings.*` 返回的 `代码|消息` 错误格式；无有效代码时返回 `None`。
pub fn split_settings_error(raw: &str) -> Option<(SettingsErrorCode, &str)> {
    let (code_str, msg) = raw.split_once('|')?;
    let code = match code_str {
        "A" => SettingsErrorCode::Argument,
        "I" => SettingsErrorCode::InvalidData,
        "J" => SettingsErrorCode::Json,
        "IO" => SettingsErrorCode::Io,
        "U" => SettingsErrorCode::Unauthorized,
        "NF" => SettingsErrorCode::NotFound,
        "NS" => SettingsErrorCode::NotSupported,
        _ => return None,
    };
    Some((code, msg))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn splits_all_known_settings_error_codes() {
        assert_eq!(
            split_settings_error("A|参数为空"),
            Some((SettingsErrorCode::Argument, "参数为空"))
        );
        assert_eq!(
            split_settings_error("I|版本无效"),
            Some((SettingsErrorCode::InvalidData, "版本无效"))
        );
        assert_eq!(
            split_settings_error("J|解析失败"),
            Some((SettingsErrorCode::Json, "解析失败"))
        );
        assert_eq!(
            split_settings_error("IO|写入冲突"),
            Some((SettingsErrorCode::Io, "写入冲突"))
        );
        assert_eq!(
            split_settings_error("U|无权限"),
            Some((SettingsErrorCode::Unauthorized, "无权限"))
        );
        assert_eq!(
            split_settings_error("NF|不存在"),
            Some((SettingsErrorCode::NotFound, "不存在"))
        );
        assert_eq!(
            split_settings_error("NS|状态不支持"),
            Some((SettingsErrorCode::NotSupported, "状态不支持"))
        );
        assert_eq!(split_settings_error("普通消息没有前缀"), None);
        assert_eq!(split_settings_error("UNKNOWN|未知代码"), None);
    }
}
