use std::io::Read;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::sync::mpsc;
use std::time::{Duration, Instant};

use serde::Deserialize;
use windows::Win32::Foundation::{CloseHandle, HANDLE};
use windows::Win32::Storage::FileSystem::{
    CreateFileW, FILE_ATTRIBUTE_NORMAL, FILE_SHARE_DELETE, FILE_SHARE_READ, FILE_TYPE_DISK,
    GetFileAttributesW, GetFileType, OPEN_EXISTING, ReadFile,
};
use windows::Win32::System::Environment::ExpandEnvironmentStringsW;
use windows::core::PCWSTR;

use crate::error::AppError;

pub const MAXIMUM_FILE_BYTES: usize = 16 * 1024;
const PIPE_PREFIX: &str = "mediatools.bosskey.";

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct BossKeyLaunchParameters {
    pub pipe_name: String,
    pub main_pid: i32,
    pub main_start_ticks_utc: i64,
    pub main_hwnd: i64,
}

impl BossKeyLaunchParameters {
    pub fn legacy_arguments(&self) -> [String; 4] {
        [
            self.pipe_name.clone(),
            self.main_pid.to_string(),
            self.main_start_ticks_utc.to_string(),
            self.main_hwnd.to_string(),
        ]
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct ParamsDocument {
    pipe_name: String,
    main_pid: i32,
    main_start_ticks_utc: i64,
    main_hwnd: i64,
}

fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

fn parse_digits_u64(s: &str) -> Option<u64> {
    if s.is_empty() || !s.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    let mut value: u64 = 0;
    for b in s.bytes() {
        value = value.checked_mul(10)?.checked_add((b - b'0') as u64)?;
    }
    Some(value)
}

pub fn try_parse_legacy(args: &[String]) -> Option<BossKeyLaunchParameters> {
    if args.len() != 4 {
        return None;
    }
    let first = &args[0];
    let rest = first.strip_prefix(PIPE_PREFIX)?;
    if !crate::protocol::is_guid_n(rest) {
        return None;
    }
    let pid = parse_digits_u64(&args[1])?;
    if pid == 0 || pid > i32::MAX as u64 {
        return None;
    }
    let ticks = parse_digits_u64(&args[2])?;
    if ticks > i64::MAX as u64 {
        return None;
    }
    let hwnd = parse_digits_u64(&args[3])?;
    if hwnd == 0 || hwnd > i64::MAX as u64 {
        return None;
    }
    Some(BossKeyLaunchParameters {
        pipe_name: first.clone(),
        main_pid: pid as i32,
        main_start_ticks_utc: ticks as i64,
        main_hwnd: hwnd as i64,
    })
}

pub fn read_params_file(path: &str) -> Result<BossKeyLaunchParameters, AppError> {
    let full_path = std::path::absolute(path).map_err(|e| AppError::from_io(&e))?;
    let full_text = full_path.to_string_lossy().to_string();
    let bytes = full_text.as_bytes();
    if bytes.len() < 3 || !bytes[0].is_ascii_alphabetic() || bytes[1] != b':' || bytes[2] != b'\\' {
        return Err(AppError::invalid_data(
            "老板键参数必须是本地磁盘文件，不能是UNC或设备路径。",
        ));
    }
    let wide = to_wide(&full_text);
    let attrs = unsafe { GetFileAttributesW(PCWSTR(wide.as_ptr())) };
    if attrs == u32::MAX {
        let err = unsafe { windows::Win32::Foundation::GetLastError() };
        return Err(AppError::win32(
            err.0,
            format!("无法读取参数文件：{full_text}"),
        ));
    }
    if (attrs & (0x10 | 0x400 | 0x40)) != 0 {
        return Err(AppError::invalid_data("老板键参数必须是普通文件。"));
    }
    let handle = unsafe {
        CreateFileW(
            PCWSTR(wide.as_ptr()),
            0x8000_0000, // GENERIC_READ
            FILE_SHARE_READ | FILE_SHARE_DELETE,
            None,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            None,
        )
    }
    .map_err(|e| AppError::windows(&e, None))?;
    let handle = OwnedFileHandle(handle);
    let file_type = unsafe { GetFileType(handle.0) };
    if file_type != FILE_TYPE_DISK {
        return Err(AppError::invalid_data("老板键参数不能是管道或设备流。"));
    }
    let mut buffer = vec![0u8; MAXIMUM_FILE_BYTES + 1];
    let mut size = 0usize;
    while size < buffer.len() {
        let mut read = 0u32;
        let result =
            unsafe { ReadFile(handle.0, Some(&mut buffer[size..]), Some(&mut read), None) };
        if let Err(e) = result {
            return Err(AppError::windows(&e, None));
        }
        if read == 0 {
            break;
        }
        size += read as usize;
    }
    if size > MAXIMUM_FILE_BYTES {
        return Err(AppError::invalid_data("老板键启动参数文件超限。"));
    }
    let mut document: ParamsDocument = serde_json::from_slice(&buffer[..size])
        .map_err(|e| AppError::new("System.Text.Json.JsonException", e.to_string()))?;
    let args = [
        std::mem::take(&mut document.pipe_name),
        document.main_pid.to_string(),
        document.main_start_ticks_utc.to_string(),
        document.main_hwnd.to_string(),
    ];
    try_parse_legacy(&args).ok_or_else(|| AppError::invalid_data("老板键启动参数无效。"))
}

struct OwnedFileHandle(HANDLE);
impl Drop for OwnedFileHandle {
    fn drop(&mut self) {
        unsafe {
            let _ = CloseHandle(self.0);
        }
    }
}

pub fn try_parse_arguments(args: &[String]) -> Option<BossKeyLaunchParameters> {
    if args.len() == 2 && args[0] == "--params-file" {
        let path = args[1].clone();
        let (tx, rx) = mpsc::channel();
        let _ = std::thread::Builder::new()
            .name("bosskey-params".to_string())
            .spawn(move || {
                let result = read_params_file(&path);
                let _ = tx.send(result.is_ok().then_some(result));
            });
        return match rx.recv_timeout(Duration::from_secs(5)) {
            Ok(Some(Ok(parameters))) => Some(parameters),
            _ => None,
        };
    }
    try_parse_legacy(args)
}

pub const TASK_NAME: &str = "MediaTools-BossKeyAgent";
const HANDOFF_FILE_NAME: &str = "bosskey-launch.json";

fn schtasks_path() -> PathBuf {
    let system_root = std::env::var("SystemRoot").unwrap_or_else(|_| "C:\\Windows".to_string());
    Path::new(&system_root)
        .join("System32")
        .join("schtasks.exe")
}

fn tag_local_name(tag: &str) -> &str {
    let name = tag.split_whitespace().next().unwrap_or("");
    let name = name.trim_end_matches('/');
    match name.rsplit(':').next() {
        Some(v) => v,
        None => name,
    }
}

/// Finds the first `<local ...>inner</local>` element content (no attribute parsing).
fn find_element_inner(xml: &str, local: &str) -> Option<(usize, usize)> {
    let bytes = xml.as_bytes();
    let mut i = 0usize;
    while i < bytes.len() {
        if bytes[i] != b'<' {
            i += 1;
            continue;
        }
        let start = i + 1;
        if start < bytes.len() && matches!(bytes[start], b'/' | b'!' | b'?') {
            i = start;
            continue;
        }
        let Some(rel_end) = xml[start..].find('>') else {
            break;
        };
        let end = start + rel_end;
        let tag_content = &xml[start..end];
        let self_closing = tag_content.trim_end().ends_with('/');
        if tag_local_name(tag_content) == local && !self_closing {
            let inner_start = end + 1;
            // Find the matching closing tag of this local name.
            let mut cursor = inner_start;
            while let Some(rel) = xml[cursor..].find("</") {
                let close_start = cursor + rel;
                let close_end_rel = xml[close_start + 2..].find('>')?;
                let name = xml[close_start + 2..close_start + 2 + close_end_rel].trim();
                if name.rsplit(':').next().unwrap_or(name) == local {
                    return Some((inner_start, close_start));
                }
                cursor = close_start + 2 + close_end_rel + 1;
            }
            // Self-closing child or no closing tag; treat as empty.
            return Some((inner_start, inner_start));
        }
        i = end + 1;
    }
    None
}

fn decode_xml_text(text: &str) -> String {
    text.replace("&lt;", "<")
        .replace("&gt;", ">")
        .replace("&quot;", "\"")
        .replace("&apos;", "'")
        .replace("&amp;", "&")
}

pub fn extract_task_command(xml: Option<&str>) -> Option<String> {
    let xml = xml?;
    if xml.trim().is_empty() {
        return None;
    }
    let (exec_start, exec_end) = find_element_inner(xml, "Exec")?;
    let exec = &xml[exec_start..exec_end];
    let (cmd_start, cmd_end) = find_element_inner(exec, "Command")?;
    let command = decode_xml_text(exec[cmd_start..cmd_end].trim())
        .trim_matches('"')
        .to_string();
    let command = command.as_str();
    if command.trim().is_empty() {
        None
    } else {
        Some(command.to_string())
    }
}

fn expand_environment_variables(value: &str) -> Option<String> {
    let wide = to_wide(value);
    let required = unsafe { ExpandEnvironmentStringsW(PCWSTR(wide.as_ptr()), None) };
    if required == 0 {
        return None;
    }
    let mut buffer = vec![0u16; required as usize];
    let written = unsafe { ExpandEnvironmentStringsW(PCWSTR(wide.as_ptr()), Some(&mut buffer)) };
    if written == 0 || written > buffer.len() as u32 {
        return None;
    }
    let end = buffer.iter().position(|&c| c == 0).unwrap_or(buffer.len());
    Some(String::from_utf16_lossy(&buffer[..end]))
}

pub fn is_task_path_valid(xml: Option<&str>, expected_executable: &str) -> (bool, Option<String>) {
    let existing = extract_task_command(xml);
    let Some(command) = existing.clone() else {
        return (false, None);
    };
    if command.trim().is_empty() {
        return (false, existing);
    }
    let Some(expanded) = expand_environment_variables(&command) else {
        return (false, existing);
    };
    let Ok(actual) = std::path::absolute(&expanded) else {
        return (false, existing);
    };
    let Ok(expected) = std::path::absolute(expected_executable) else {
        return (false, existing);
    };
    let same = actual
        .to_string_lossy()
        .to_lowercase()
        .eq(&expected.to_string_lossy().to_lowercase());
    (same && actual.is_file(), existing)
}

fn decode_process_output(bytes: &[u8]) -> String {
    if bytes.len() >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE {
        let units: Vec<u16> = bytes[2..]
            .as_chunks::<2>()
            .0
            .iter()
            .map(|c| u16::from_le_bytes(*c))
            .collect();
        String::from_utf16_lossy(&units)
    } else if bytes.len() >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF {
        String::from_utf8_lossy(&bytes[3..]).to_string()
    } else {
        String::from_utf8_lossy(bytes).to_string()
    }
}

fn spawn_redirected(mut command: Command) -> std::io::Result<std::process::Child> {
    use std::os::windows::process::CommandExt;
    command
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .creation_flags(0x0800_0000); // CREATE_NO_WINDOW
    command.spawn()
}

fn wait_with_timeout(
    child: &mut std::process::Child,
    timeout: Duration,
) -> Result<Option<i32>, std::io::Error> {
    let deadline = Instant::now() + timeout;
    loop {
        if let Some(status) = child.try_wait()? {
            return Ok(Some(status.code().unwrap_or(-1)));
        }
        if Instant::now() >= deadline {
            return Ok(None);
        }
        std::thread::sleep(Duration::from_millis(10));
    }
}

fn take_pipe_output(
    handle: Option<impl Read + Send + 'static>,
) -> std::thread::JoinHandle<Vec<u8>> {
    std::thread::spawn(move || {
        let mut bytes = Vec::new();
        if let Some(mut stream) = handle {
            let _ = stream.read_to_end(&mut bytes);
        }
        bytes
    })
}

pub fn try_query_task_xml(task_name: &str) -> (bool, Option<String>, String) {
    let mut command = Command::new(schtasks_path());
    command.args(["/Query", "/TN", task_name, "/XML"]);
    let mut child = match spawn_redirected(command) {
        Ok(child) => child,
        Err(error) => return (false, None, format!("查询计划任务失败：{error}")),
    };
    let stdout_thread = take_pipe_output(child.stdout.take());
    let stderr_thread = take_pipe_output(child.stderr.take());
    let status = match wait_with_timeout(&mut child, Duration::from_secs(10)) {
        Ok(Some(code)) => code,
        Ok(None) => {
            let _ = child.kill();
            let _ = child.wait();
            return (false, None, "查询计划任务超时。".to_string());
        }
        Err(error) => {
            let _ = child.kill();
            let _ = child.wait();
            return (false, None, format!("查询计划任务失败：{error}"));
        }
    };
    let stdout = decode_process_output(&stdout_thread.join().unwrap_or_default());
    let _stderr = decode_process_output(&stderr_thread.join().unwrap_or_default());
    if status != 0 || stdout.trim().is_empty() {
        return (
            false,
            None,
            format!("未找到或无法读取计划任务（代码 {status}）。"),
        );
    }
    (true, Some(stdout), "已读取计划任务配置。".to_string())
}

pub fn create_task_command(executable: &str, handoff_directory: &str) -> Command {
    let mut command = Command::new(schtasks_path());
    let handoff = Path::new(handoff_directory).join(HANDOFF_FILE_NAME);
    let task_run = format!("\"{executable}\" --params-file \"{}\"", handoff.display());
    command
        .arg("/Create")
        .arg("/TN")
        .arg(TASK_NAME)
        .arg("/TR")
        .arg(task_run)
        .arg("/SC")
        .arg("ONCE")
        .arg("/ST")
        .arg("00:00")
        .arg("/RL")
        .arg("HIGHEST")
        .arg("/F");
    command
}

pub fn try_create_task(executable: &str, handoff_directory: &str) -> (bool, String) {
    let command = create_task_command(executable, handoff_directory);
    let mut child = match spawn_redirected(command) {
        Ok(child) => child,
        Err(error) => return (false, format!("注册失败：{error}")),
    };
    let stdout_thread = take_pipe_output(child.stdout.take());
    let stderr_thread = take_pipe_output(child.stderr.take());
    let code = match wait_with_timeout(&mut child, Duration::from_secs(15)) {
        Ok(Some(code)) => code,
        Ok(None) => {
            let _ = child.kill();
            let _ = child.wait();
            return (false, "schtasks 注册超时。".to_string());
        }
        Err(error) => {
            let _ = child.kill();
            let _ = child.wait();
            return (false, format!("注册失败：{error}"));
        }
    };
    let stdout = decode_process_output(&stdout_thread.join().unwrap_or_default());
    let stderr = decode_process_output(&stderr_thread.join().unwrap_or_default());
    let combined = format!("{stdout}{stderr}").replace("\r\n", " ");
    let mut trace = combined.trim().to_string();
    if trace.chars().count() > 400 {
        trace = trace.chars().take(400).collect();
    }
    let _ = trace;
    let detail = if code == 0 {
        format!("已更新计划任务（{executable}）。")
    } else {
        format!("退出码{code}（可能需要管理员授权后自动修复路径：{executable}）")
    };
    (code == 0, detail)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn legacy_validation() {
        let good_pipe = format!("mediatools.bosskey.{}", "a".repeat(32));
        let ok = try_parse_legacy(&[
            good_pipe.clone(),
            "123".to_string(),
            "456".to_string(),
            "789".to_string(),
        ])
        .unwrap();
        assert_eq!(ok.main_pid, 123);
        assert_eq!(ok.main_start_ticks_utc, 456);
        assert_eq!(ok.main_hwnd, 789);
        assert!(
            try_parse_legacy(&[
                good_pipe.clone(),
                "0".to_string(),
                "1".to_string(),
                "1".to_string()
            ])
            .is_none()
        );
        assert!(
            try_parse_legacy(&[
                good_pipe.clone(),
                "-1".to_string(),
                "1".to_string(),
                "1".to_string()
            ])
            .is_none()
        );
        assert!(
            try_parse_legacy(&[
                format!("mediatools.bosskey.{}", "g".repeat(32)),
                "1".to_string(),
                "1".to_string(),
                "1".to_string()
            ])
            .is_none()
        );
        assert!(
            try_parse_legacy(&[
                good_pipe,
                "1".to_string(),
                "1".to_string(),
                "1".to_string(),
                "extra".to_string()
            ])
            .is_none()
        );
    }

    #[test]
    fn params_file_roundtrip_and_safety() {
        let dir =
            std::env::temp_dir().join(format!("mt-bk-test-{}", uuid::Uuid::new_v4().simple()));
        std::fs::create_dir_all(&dir).unwrap();
        let file = dir.join("params.json");
        let json = r#"{"pipeName":"mediatools.bosskey.0123456789abcdef0123456789abcdef","mainPid":123,"mainStartTicksUtc":456,"mainHwnd":789}"#;
        std::fs::write(&file, json).unwrap();
        let parsed = read_params_file(file.to_str().unwrap()).unwrap();
        assert_eq!(parsed.main_pid, 123);
        assert_eq!(parsed.main_hwnd, 789);

        let unknown = dir.join("unknown.json");
        std::fs::write(
            &unknown,
            r#"{"pipeName":"mediatools.bosskey.0123456789abcdef0123456789abcdef","mainPid":1,"mainStartTicksUtc":2,"mainHwnd":3,"extra":4}"#,
        )
        .unwrap();
        assert!(read_params_file(unknown.to_str().unwrap()).is_err());

        let big = dir.join("big.json");
        std::fs::write(&big, vec![b' '; MAXIMUM_FILE_BYTES + 1]).unwrap();
        assert_eq!(
            read_params_file(big.to_str().unwrap()).unwrap_err().message,
            "老板键启动参数文件超限。"
        );

        let sub = dir.join("sub");
        std::fs::create_dir_all(&sub).unwrap();
        assert_eq!(
            read_params_file(sub.to_str().unwrap()).unwrap_err().message,
            "老板键参数必须是普通文件。"
        );
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn task_command_extraction() {
        let xml = r#"<?xml version="1.0"?><Task xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task"><Actions><Exec><Command> "C:\Program Files\x\agent.exe" </Command></Exec></Actions></Task>"#;
        assert_eq!(
            extract_task_command(Some(xml)).as_deref(),
            Some(r#"C:\Program Files\x\agent.exe"#)
        );
        assert_eq!(extract_task_command(Some("not xml")), None);
    }
}
