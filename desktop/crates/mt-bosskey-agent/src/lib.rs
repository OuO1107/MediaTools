#![allow(unsafe_code)]
#![allow(dead_code)]
#![cfg_attr(test, allow(clippy::unwrap_used))]

mod agent_loop;
mod audio;
mod diagnostics;
mod error;
mod exit_guard;
mod launch;
mod native;
mod protocol;
mod recovery;
mod session;
mod targets;
mod tray;
mod winutil;

pub fn run_main(args: &[String]) -> i32 {
    match agent_loop::run(args) {
        Ok(code) => code,
        Err(error) => {
            if error.identity {
                return 10;
            }
            let type_name = error.kind.rsplit('.').next().unwrap_or(error.kind);
            diagnostics::debug_write(&format!(
                "[BossKeyAgent] {type_name}: 0x{:08X}",
                error.hresult
            ));
            diagnostics::report_startup_failure(&error.to_log_string());
            1
        }
    }
}
