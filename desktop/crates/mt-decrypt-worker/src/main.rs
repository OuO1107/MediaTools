#![allow(unsafe_code)]

//! 短生命周期剪映草稿解密子进程：
//! 只通过当前用户命名管道接收密文与组件目录，调用 videoeditor.dll 解密并返回明文，
//! 批量解完或主进程退出即立刻退出，由操作系统一次性回收原生 DLL 映射与 C++ 堆内存。

mod native;
mod pipe;
mod protocol;

use windows::Win32::Foundation::CloseHandle;
use windows::Win32::System::Threading::{
    INFINITE, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_SYNCHRONIZE,
    WaitForSingleObject,
};

const PARENT_WATCH_THREAD_NAME: &str = "MediaTools.DecryptWorker.ParentWatch";
const HANG_ENVIRONMENT_VARIABLE: &str = "MEDIATOOLS_TEST_DECRYPT_WORKER_HANG";
const CONNECT_TIMEOUT_MS: u64 = 10_000;

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let exit_code = run_from_args(&args);
    std::process::exit(exit_code);
}

fn run_from_args(args: &[String]) -> i32 {
    let (pipe_name, parent_pid) = parse_args(args);
    let Some(pipe_name) = pipe_name else {
        return 2;
    };
    if pipe_name.trim().is_empty() {
        return 2;
    }

    // 守护：若主进程异常崩退，子进程绝不孤儿驻留。
    if parent_pid > 0 {
        start_parent_monitor(parent_pid as u32);
    }

    let mut stream = match pipe::connect_pipe(&pipe_name, CONNECT_TIMEOUT_MS) {
        Ok(stream) => stream,
        Err(pipe::ConnectError::Timeout) => return 3,
        Err(pipe::ConnectError::Other) => return 1,
    };

    match serve(&mut stream) {
        Ok(()) => 0,
        Err(ServeError::Closed) => 0,
        Err(ServeError::Protocol) => 1,
    }
}

enum ServeError {
    Closed,
    Protocol,
}

fn serve(stream: &mut pipe::PipeStream) -> Result<(), ServeError> {
    loop {
        let request = match protocol::try_read_request(stream) {
            Ok(Some(request)) => request,
            Ok(None) => return Ok(()),
            Err(protocol::ProtocolError::InvalidData(_)) => return Err(ServeError::Protocol),
            Err(_) => return Err(ServeError::Closed),
        };
        if request.command == protocol::CMD_QUIT {
            break;
        }
        if request.command != protocol::CMD_DECRYPT {
            break;
        }
        if std::env::var(HANG_ENVIRONMENT_VARIABLE).is_ok_and(|value| value == "1") {
            loop {
                std::thread::park();
            }
        }

        let (status, detail, plaintext) =
            match native::invoke_decrypt_detailed(&request.directory, &request.payload) {
                Ok(attempt) => {
                    let status = if attempt.succeeded {
                        protocol::STATUS_OK
                    } else {
                        protocol::STATUS_FAILED
                    };
                    (status, attempt.detail, attempt.plaintext)
                }
                Err(error) => (
                    protocol::STATUS_EXCEPTION,
                    error.message().to_string(),
                    Vec::new(),
                ),
            };
        match protocol::write_response(stream, status, &detail, &plaintext) {
            Ok(()) => {}
            Err(protocol::ProtocolError::InvalidData(_)) => return Err(ServeError::Protocol),
            Err(_) => return Err(ServeError::Closed),
        }
    }
    Ok(())
}

fn parse_args(args: &[String]) -> (Option<String>, i32) {
    let mut pipe_name: Option<String> = None;
    let mut parent_pid: i32 = 0;
    let mut index = 0usize;
    while index < args.len() {
        if args[index] == "--pipe" && index + 1 < args.len() {
            index += 1;
            pipe_name = Some(args[index].clone());
        } else if args[index] == "--parent-pid" && index + 1 < args.len() {
            index += 1;
            parent_pid = parse_net_int(&args[index]);
        }
        index += 1;
    }
    (pipe_name, parent_pid)
}

/// 等价于 `int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)`：
/// 允许首尾 ASCII 空白、可选正负号与十进制数字；失败返回 0。
fn parse_net_int(text: &str) -> i32 {
    let trimmed = text.trim_matches(|c: char| matches!(c, '\u{0009}'..='\u{000D}' | ' '));
    let mut chars = trimmed.chars();
    let first = chars.next();
    let (negative, digits) = match first {
        None => return 0,
        Some('+') => (false, chars.as_str()),
        Some('-') => (true, chars.as_str()),
        Some(_) => (false, trimmed),
    };
    if digits.is_empty() || !digits.bytes().all(|b| b.is_ascii_digit()) {
        return 0;
    }
    let mut magnitude: i64 = 0;
    for byte in digits.bytes() {
        magnitude = magnitude * 10 + i64::from(byte - b'0');
        if magnitude > 2_147_483_648 {
            return 0;
        }
    }
    let signed = if negative { -magnitude } else { magnitude };
    if signed < i64::from(i32::MIN) || signed > i64::from(i32::MAX) {
        return 0;
    }
    signed as i32
}

fn start_parent_monitor(parent_pid: u32) {
    let _ = std::thread::Builder::new()
        .name(PARENT_WATCH_THREAD_NAME.to_string())
        .spawn(move || {
            // SAFETY: 只请求查询与同步权限；句柄在等待结束后关闭。
            unsafe {
                if let Ok(handle) = OpenProcess(
                    PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SYNCHRONIZE,
                    false,
                    parent_pid,
                ) {
                    let _ = WaitForSingleObject(handle, INFINITE);
                    let _ = CloseHandle(handle);
                }
            }
            std::process::exit(0);
        });
}

#[cfg(test)]
mod tests {
    use super::*;

    fn strings(items: &[&str]) -> Vec<String> {
        items.iter().map(|item| (*item).to_string()).collect()
    }

    #[test]
    fn parses_pipe_and_parent_pid_arguments() {
        let (pipe, pid) = parse_args(&strings(&["--pipe", "MediaTools.DecryptWorker.abc"]));
        assert_eq!(pipe.as_deref(), Some("MediaTools.DecryptWorker.abc"));
        assert_eq!(pid, 0);

        let (pipe, pid) = parse_args(&strings(&["--parent-pid", "1234", "--pipe", "p"]));
        assert_eq!(pipe.as_deref(), Some("p"));
        assert_eq!(pid, 1234);

        let (pipe, pid) = parse_args(&strings(&[
            "--pipe",
            "first",
            "--pipe",
            "second",
            "--parent-pid",
            "12",
            "--parent-pid",
            " 34 ",
        ]));
        assert_eq!(pipe.as_deref(), Some("second"));
        assert_eq!(pid, 34);
    }

    #[test]
    fn ignores_missing_or_invalid_argument_values() {
        let (pipe, pid) = parse_args(&strings(&[]));
        assert_eq!(pipe, None);
        assert_eq!(pid, 0);

        let (pipe, pid) = parse_args(&strings(&["--pipe"]));
        assert_eq!(pipe, None);
        assert_eq!(pid, 0);

        let (pipe, pid) = parse_args(&strings(&["--parent-pid"]));
        assert_eq!(pipe, None);
        assert_eq!(pid, 0);

        // --pipe 会把紧随其后的 --parent-pid 当作自己的值，与 C# 循环一致。
        let (pipe, pid) = parse_args(&strings(&["--pipe", "--parent-pid", "99"]));
        assert_eq!(pipe.as_deref(), Some("--parent-pid"));
        assert_eq!(pid, 0);

        // 前一次有效、后一次无效时，TryParse 失败会覆盖为 0。
        let (_, pid) = parse_args(&strings(&[
            "--parent-pid",
            "50",
            "--parent-pid",
            "not-a-number",
        ]));
        assert_eq!(pid, 0);
    }

    #[test]
    fn net_int_parsing_matches_dotnet_number_styles_integer() {
        assert_eq!(parse_net_int("123"), 123);
        assert_eq!(parse_net_int(" 42 "), 42);
        assert_eq!(parse_net_int("\t\n\r\u{000B}\u{000C}7\u{000D}"), 7);
        assert_eq!(parse_net_int("+7"), 7);
        assert_eq!(parse_net_int("-5"), -5);
        assert_eq!(parse_net_int("2147483647"), i32::MAX);
        assert_eq!(parse_net_int("-2147483648"), i32::MIN);
        assert_eq!(parse_net_int("2147483648"), 0);
        assert_eq!(parse_net_int("-2147483649"), 0);
        assert_eq!(parse_net_int("999999999999999999999999999999"), 0);
        assert_eq!(parse_net_int(""), 0);
        assert_eq!(parse_net_int("   "), 0);
        assert_eq!(parse_net_int("+"), 0);
        assert_eq!(parse_net_int("-"), 0);
        assert_eq!(parse_net_int("+-1"), 0);
        assert_eq!(parse_net_int("1 2"), 0);
        assert_eq!(parse_net_int("12x"), 0);
        assert_eq!(parse_net_int("1.5"), 0);
        assert_eq!(parse_net_int("000001"), 1);
        assert_eq!(parse_net_int("１２"), 0);
    }
}
