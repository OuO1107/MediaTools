pub(crate) mod probe;

use crate::{Cancellation, ProcessingError};
use std::io::{Read, Write};
use std::os::windows::process::CommandExt;
use std::process::{Child, ChildStdout, Command, ExitStatus, Output, Stdio};
use std::thread;
use std::time::{Duration, Instant};

fn read_pipe(mut pipe: impl Read) -> Result<Vec<u8>, ProcessingError> {
    let mut bytes = Vec::new();
    pipe.read_to_end(&mut bytes)
        .map_err(|e| format!("读取媒体工具输出失败：{e}"))?;
    Ok(bytes)
}

// 管道线程启动失败或提前返回时也要先结束子进程，否则 scope 会卡在读取端。
struct RunningTool(Child);

impl Drop for RunningTool {
    fn drop(&mut self) {
        if !matches!(self.0.try_wait(), Ok(Some(_))) {
            let _ = self.0.kill();
            let _ = self.0.wait();
        }
    }
}

// 独立构建不含媒体操作的模块时也允许加载这个宿主。
#[allow(dead_code)]
pub(crate) fn run_tool(
    program: &str,
    args: &[String],
    timeout: Duration,
    cancel: &Cancellation,
) -> Result<Output, ProcessingError> {
    run_tool_with_input(program, args, None, timeout, cancel)
}

pub(crate) fn run_tool_with_input(
    program: &str,
    args: &[String],
    input: Option<Vec<u8>>,
    timeout: Duration,
    cancel: &Cancellation,
) -> Result<Output, ProcessingError> {
    let (status, stdout, stderr) =
        run_tool_streaming(program, args, input, timeout, cancel, read_pipe)?;
    Ok(Output {
        status,
        stdout,
        stderr,
    })
}

// 允许长音轨边读边计算峰值，子进程和管道仍由统一的超时、取消逻辑回收。
pub(crate) fn run_tool_streaming<T: Send>(
    program: &str,
    args: &[String],
    input: Option<Vec<u8>>,
    timeout: Duration,
    cancel: &Cancellation,
    read_stdout: impl FnOnce(ChildStdout) -> Result<T, ProcessingError> + Send,
) -> Result<(ExitStatus, T, Vec<u8>), ProcessingError> {
    const CREATE_NO_WINDOW: u32 = 0x08000000;
    cancel.check()?;
    let mut command = Command::new(program);
    command
        .args(args)
        .creation_flags(CREATE_NO_WINDOW)
        .stdin(if input.is_some() {
            Stdio::piped()
        } else {
            Stdio::null()
        })
        .stdout(Stdio::piped())
        .stderr(Stdio::piped());
    if let Some(root) = std::env::var_os("MEDIATOOLS_TEST_ROOT").filter(|s| !s.is_empty()) {
        command
            .env_remove("FFREPORT")
            .env("TEMP", &root)
            .env("TMP", root);
        if let Some(dir) = std::path::Path::new(program).parent() {
            command.current_dir(dir);
        }
    }
    thread::scope(|scope| {
        let mut child = RunningTool(
            command
                .spawn()
                .map_err(|e| format!("无法启动 {program}：{e}"))?,
        );
        let start = Instant::now();
        let stdout = child.0.stdout.take().unwrap();
        let stderr = child.0.stderr.take().unwrap();
        let out = scope.spawn(move || read_stdout(stdout));
        let err = scope.spawn(move || read_pipe(stderr));
        let writer = input.map(|bytes| {
            let mut stdin = child.0.stdin.take().unwrap();
            // 写完即释放源像素，避免整块缓冲和编码器的内存峰值重叠。
            scope.spawn(move || stdin.write_all(&bytes))
        });
        let status = loop {
            cancel.check()?;
            if let Some(status) = child
                .0
                .try_wait()
                .map_err(|e| format!("等待媒体工具失败：{e}"))?
            {
                break status;
            }
            if start.elapsed() >= timeout {
                return Err(ProcessingError::TimedOut);
            }
            thread::sleep(Duration::from_millis(5));
        };
        if let Some(writer) = writer {
            let result = writer
                .join()
                .map_err(|_| "媒体输入写入线程异常".to_owned())?;
            if status.success() {
                result.map_err(|e| format!("写入媒体工具失败：{e}"))?;
            }
        }
        let stdout = out
            .join()
            .map_err(|_| "媒体输出读取线程异常".to_owned())??;
        let stderr = err
            .join()
            .map_err(|_| "媒体错误读取线程异常".to_owned())??;
        Ok((status, stdout, stderr))
    })
}
