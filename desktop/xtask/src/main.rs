mod contract;
mod ops;
mod rules;

use std::path::{Path, PathBuf};
use std::process::{Command, ExitCode};

fn desktop_root() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .parent()
        .map(PathBuf::from)
        .expect("xtask must sit under desktop/")
}

fn repo_root() -> PathBuf {
    desktop_root()
        .parent()
        .map(PathBuf::from)
        .expect("desktop/ must sit under repo root")
}

fn run_step(desktop: &Path, title: &str, args: &[&str]) -> Result<(), String> {
    eprintln!("==> {title}: cargo {}", args.join(" "));
    let status = Command::new("cargo")
        .args(args)
        .current_dir(desktop)
        .status()
        .map_err(|e| format!("无法启动 cargo（{title}）：{e}"))?;
    if !status.success() {
        return Err(format!("{title} 失败，退出码 {:?}", status.code()));
    }
    Ok(())
}

fn run_ci(desktop: &Path, repo: &Path) -> Result<(), String> {
    run_step(desktop, "fmt", &["fmt", "--all", "--", "--check"])?;
    run_step(
        desktop,
        "clippy",
        &[
            "clippy",
            "--workspace",
            "--all-targets",
            "--",
            "-D",
            "warnings",
        ],
    )?;
    run_step(
        desktop,
        "windows check",
        &["check", "--workspace", "--target", "x86_64-pc-windows-msvc"],
    )?;
    run_step(desktop, "test", &["test", "--workspace"])?;
    contract::check(repo, desktop)?;
    rules::check(desktop)?;
    eprintln!("==> xtask ci 全部通过");
    Ok(())
}

fn main() -> ExitCode {
    let desktop = desktop_root();
    let repo = repo_root();
    let cmd = std::env::args().nth(1).unwrap_or_default();
    let result = match cmd.as_str() {
        "ops" => ops::generate(&repo, &desktop),
        "contract" => contract::check(&repo, &desktop),
        "rules" => rules::check(&desktop),
        "ci" => run_ci(&desktop, &repo),
        _ => Err("用法: cargo xtask <ops|contract|rules|ci>".to_string()),
    };
    match result {
        Ok(()) => ExitCode::SUCCESS,
        Err(msg) => {
            eprintln!("xtask 错误：{msg}");
            ExitCode::FAILURE
        }
    }
}
