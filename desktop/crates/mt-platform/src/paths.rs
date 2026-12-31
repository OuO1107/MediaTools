use std::path::{Path, PathBuf};

/// 应用配置与缓存路径（严格对齐 `AppPaths.cs` 默认路径、回退探活链与 `MEDIATOOLS_TEST_ROOT` 隔离）。
#[derive(Debug, Clone)]
pub struct AppPaths {
    pub app_folder: PathBuf,
    pub settings_file: PathBuf,
    pub dependencies_folder: PathBuf,
    pub base_directory: PathBuf,
    pub test_root: Option<PathBuf>,
}

impl AppPaths {
    pub fn resolve() -> Self {
        if let Some(test_root) = detect_test_root() {
            return Self::for_test_root(test_root);
        }

        let base_directory = std::env::current_exe()
            .ok()
            .and_then(|p| p.parent().map(Path::to_path_buf))
            .or_else(|| std::env::current_dir().ok())
            .unwrap_or_else(|| PathBuf::from("."));

        let roaming = dirs::config_dir()
            .map(|d| d.join("MediaTools"))
            .unwrap_or_else(|| base_directory.join("data"));
        let local = dirs::data_local_dir()
            .map(|d| d.join("MediaTools"))
            .unwrap_or_else(|| roaming.clone());
        let temp = std::env::temp_dir().join("MediaTools");
        let fallback_data = base_directory.join("data");

        let app_folder =
            pick_writable_dir(&[roaming.clone(), local.clone(), temp.clone(), fallback_data])
                .unwrap_or(roaming);
        let settings_file = app_folder.join("settings.json");

        let dep_candidates = [
            local.join("Dependencies"),
            app_folder.join("Dependencies"),
            temp.join("Dependencies"),
            base_directory.join("Dependencies"),
        ];
        let dependencies_folder =
            pick_writable_dir(&dep_candidates).unwrap_or_else(|| local.join("Dependencies"));

        Self {
            app_folder,
            settings_file,
            dependencies_folder,
            base_directory,
            test_root: None,
        }
    }

    pub fn for_test_root(root: PathBuf) -> Self {
        let app_folder = root.join("Roaming").join("MediaTools");
        let settings_file = root
            .join("Local")
            .join("MediaTools.WinUI")
            .join("settings.json");
        let dependencies_folder = root.join("Local").join("MediaTools").join("Dependencies");
        let base_directory = std::env::current_exe()
            .ok()
            .and_then(|p| p.parent().map(Path::to_path_buf))
            .unwrap_or_else(|| root.clone());
        Self {
            app_folder,
            settings_file,
            dependencies_folder,
            base_directory,
            test_root: Some(root),
        }
    }

    pub fn is_isolated(&self) -> bool {
        self.test_root.is_some()
    }

    pub fn config_dir(&self) -> PathBuf {
        self.settings_file
            .parent()
            .map(Path::to_path_buf)
            .unwrap_or_else(|| self.app_folder.clone())
    }

    pub fn backups_dir(&self) -> PathBuf {
        self.config_dir().join("backups")
    }

    pub fn logs_dir(&self) -> PathBuf {
        self.app_folder.join("logs")
    }

    pub fn parser_thumbnails_dir(&self) -> PathBuf {
        self.app_folder.join("asset-parser").join("thumbnails")
    }

    pub fn parser_auth_dpapi_file(&self) -> PathBuf {
        self.config_dir().join("asset-parser").join("auth.dpapi")
    }

    pub fn mcp_state_file(&self) -> PathBuf {
        self.config_dir().join("mcp-state.json")
    }

    pub fn format_history_candidates(&self) -> Vec<String> {
        if let Some(root) = &self.test_root {
            return vec![
                root.join("Roaming")
                    .join("MediaTools")
                    .join("format-convert")
                    .join("history.json")
                    .to_string_lossy()
                    .into_owned(),
            ];
        }
        let mut out = Vec::new();
        let mut push_unique = |p: PathBuf| {
            let s = p.to_string_lossy().into_owned();
            if !out.iter().any(|x: &String| x.eq_ignore_ascii_case(&s)) {
                out.push(s);
            }
        };
        push_unique(self.app_folder.join("format-convert").join("history.json"));
        if let Some(r) = dirs::config_dir() {
            push_unique(
                r.join("MediaTools")
                    .join("format-convert")
                    .join("history.json"),
            );
        }
        if let Some(l) = dirs::data_local_dir() {
            push_unique(
                l.join("MediaTools")
                    .join("format-convert")
                    .join("history.json"),
            );
        }
        push_unique(
            std::env::temp_dir()
                .join("MediaTools")
                .join("format-convert")
                .join("history.json"),
        );
        push_unique(
            self.base_directory
                .join("data")
                .join("format-convert")
                .join("history.json"),
        );
        out
    }

    pub fn dependency_cache_candidates(&self) -> Vec<String> {
        let mut out = Vec::new();
        let mut push = |p: PathBuf| {
            let s = p.to_string_lossy().into_owned();
            if !out.iter().any(|x: &String| x.eq_ignore_ascii_case(&s)) {
                out.push(s);
            }
        };
        push(self.dependencies_folder.clone());
        if let Some(l) = dirs::data_local_dir() {
            push(l.join("MediaTools").join("Dependencies"));
        }
        if let Some(r) = dirs::config_dir() {
            push(r.join("MediaTools").join("Dependencies"));
        }
        push(std::env::temp_dir().join("MediaTools").join("Dependencies"));
        push(self.base_directory.join("Dependencies"));
        out
    }
}

fn detect_test_root() -> Option<PathBuf> {
    for arg in std::env::args().skip(1) {
        if let Some(rest) = arg.strip_prefix("--studio-test-root=") {
            let trimmed = rest.trim();
            if !trimmed.is_empty() {
                return Some(PathBuf::from(trimmed));
            }
        }
    }
    std::env::var("MEDIATOOLS_TEST_ROOT")
        .ok()
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty())
        .map(PathBuf::from)
}

fn pick_writable_dir(candidates: &[PathBuf]) -> Option<PathBuf> {
    for dir in candidates {
        if std::fs::create_dir_all(dir).is_err() {
            continue;
        }
        let probe = dir.join(format!(".mediatools-probe-{}.tmp", uuid::Uuid::new_v4()));
        if std::fs::write(&probe, b"ok").is_ok() {
            let _ = std::fs::remove_file(&probe);
            return Some(dir.clone());
        }
    }
    None
}
