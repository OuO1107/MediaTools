#![cfg_attr(windows, windows_subsystem = "windows")]

fn main() -> std::process::ExitCode {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let code = mt_bosskey_agent::run_main(&args);
    std::process::ExitCode::from(code.clamp(0, 255) as u8)
}
