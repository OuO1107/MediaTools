use std::path::{Path, PathBuf};
use std::process::Command;

fn locate_rc() -> PathBuf {
    let mut roots = Vec::new();
    if let Ok(sdk) = std::env::var("WindowsSdkDir") {
        roots.push(PathBuf::from(sdk).join("bin"));
    }
    if let Ok(pf86) = std::env::var("ProgramFiles(x86)") {
        roots.push(Path::new(&pf86).join("Windows Kits").join("10").join("bin"));
    }
    roots.push(PathBuf::from(r"C:\Program Files (x86)\Windows Kits\10\bin"));
    let mut versions = Vec::new();
    for root in roots {
        let Ok(entries) = std::fs::read_dir(&root) else {
            continue;
        };
        for entry in entries.flatten() {
            let candidate = entry.path().join("x64").join("rc.exe");
            if candidate.is_file() {
                versions.push(candidate);
            }
        }
    }
    versions.sort();
    versions
        .pop()
        .expect("rc.exe from the Windows SDK was not found")
}

fn main() {
    println!("cargo:rerun-if-changed=build.rs");
    let manifest = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../../winui/src/MediaTools.BossKeyAgent/app.manifest");
    println!("cargo:rerun-if-changed={}", manifest.display());
    assert!(
        manifest.is_file(),
        "missing BossKeyAgent manifest: {}",
        manifest.display()
    );

    // Rustc embeds a default asInvoker manifest. Compile the legacy
    // requireAdministrator manifest as an RT_MANIFEST resource and suppress
    // the default one so the UAC level matches MediaTools.BossKeyAgent.exe.
    let out_dir = PathBuf::from(std::env::var("OUT_DIR").expect("OUT_DIR"));
    let staged_manifest = out_dir.join("app.manifest");
    std::fs::copy(&manifest, &staged_manifest).expect("stage app.manifest");
    let rc_file = out_dir.join("app.rc");
    std::fs::write(
        &rc_file,
        "#pragma code_page(65001)\n1 24 \"app.manifest\"\n",
    )
    .expect("write app.rc");
    let res_file = out_dir.join("app.res");
    let status = Command::new(locate_rc())
        .arg("/nologo")
        .arg(format!("/fo{}", res_file.display()))
        .arg(&rc_file)
        .current_dir(&out_dir)
        .status()
        .expect("run rc.exe");
    assert!(status.success(), "rc.exe failed: {status}");
    println!("cargo:rustc-link-arg-bins=/MANIFEST:NO");
    println!("cargo:rustc-link-arg-bins={}", res_file.display());

    // Cargo rejects '.' in bin target crate names, so the bin is built as
    // MediaTools_BossKeyAgent and the MSVC linker output is redirected to the
    // externally expected artifact name in release builds.
    if std::env::var("PROFILE").as_deref() == Ok("release")
        && let Some(profile_dir) = out_dir
            .ancestors()
            .find(|candidate| candidate.file_name().is_some_and(|name| name == "release"))
    {
        let target = profile_dir.join("MediaTools.BossKeyAgent.exe");
        println!("cargo:rustc-link-arg-bins=/OUT:{}", target.display());
    }
}
