use std::collections::HashMap;
use std::sync::Mutex;

/// Windows 任务计划程序开机自启管理（普通权限 `LeastPrivilege`，不弹 UAC）。
pub trait StartupManager: Send + Sync {
    fn current_user_id(&self) -> String;
    fn query_task_xml(&self, task_name: &str) -> Option<String>;
    fn register_task(&self, task_name: &str, xml: &str) -> Result<(), String>;
    fn disable_task(&self, task_name: &str) -> Result<(), String>;
}

#[derive(Default)]
pub struct FakeStartupManager {
    pub user_id: String,
    pub tasks: Mutex<HashMap<String, (String, bool)>>,
}

impl StartupManager for FakeStartupManager {
    fn current_user_id(&self) -> String {
        if self.user_id.is_empty() {
            "TEST\\User".to_string()
        } else {
            self.user_id.clone()
        }
    }

    fn query_task_xml(&self, task_name: &str) -> Option<String> {
        self.tasks.lock().ok().and_then(|g| {
            g.get(task_name)
                .filter(|(_, en)| *en)
                .map(|(x, _)| x.clone())
        })
    }

    fn register_task(&self, task_name: &str, xml: &str) -> Result<(), String> {
        if let Ok(mut g) = self.tasks.lock() {
            g.insert(task_name.to_string(), (xml.to_string(), true));
        }
        Ok(())
    }

    fn disable_task(&self, task_name: &str) -> Result<(), String> {
        if let Ok(mut g) = self.tasks.lock()
            && let Some(entry) = g.get_mut(task_name)
        {
            entry.1 = false;
        }
        Ok(())
    }
}

#[cfg(windows)]
pub struct Win32StartupManager;

#[cfg(windows)]
const CREATE_NO_WINDOW: u32 = 0x0800_0000;

#[cfg(windows)]
impl StartupManager for Win32StartupManager {
    fn current_user_id(&self) -> String {
        let domain = std::env::var("USERDOMAIN").unwrap_or_default();
        let user = std::env::var("USERNAME").unwrap_or_else(|_| "User".to_string());
        if domain.is_empty() {
            user
        } else {
            format!("{domain}\\{user}")
        }
    }

    fn query_task_xml(&self, task_name: &str) -> Option<String> {
        use std::os::windows::process::CommandExt;
        let out = std::process::Command::new("schtasks.exe")
            .args(["/Query", "/TN", task_name, "/XML"])
            .creation_flags(CREATE_NO_WINDOW)
            .output()
            .ok()?;
        if !out.status.success() {
            return None;
        }
        Some(String::from_utf8_lossy(&out.stdout).into_owned())
    }

    fn register_task(&self, task_name: &str, xml: &str) -> Result<(), String> {
        use std::os::windows::process::CommandExt;
        let tmp = std::env::temp_dir().join(format!("mt-startup-{}.xml", uuid::Uuid::new_v4()));
        // 后端 settings.startup.createtaskxml 声明 UTF-16，写 UTF-16 LE BOM 供 schtasks 读取
        let mut utf16 = Vec::with_capacity(xml.len() * 2 + 2);
        utf16.extend_from_slice(&[0xFF, 0xFE]);
        for unit in xml.encode_utf16() {
            utf16.extend_from_slice(&unit.to_le_bytes());
        }
        std::fs::write(&tmp, &utf16).map_err(|e| format!("写入自启任务临时文件失败：{e}"))?;

        let out = std::process::Command::new("schtasks.exe")
            .args(["/Create", "/TN", task_name, "/XML"])
            .arg(&tmp)
            .arg("/F")
            .creation_flags(CREATE_NO_WINDOW)
            .output();
        let _ = std::fs::remove_file(&tmp);

        let out = out.map_err(|e| format!("调用 schtasks 失败：{e}"))?;
        if !out.status.success() {
            let err = String::from_utf8_lossy(&out.stderr);
            return Err(format!("注册开机自启计划任务失败：{}", err.trim()));
        }
        Ok(())
    }

    fn disable_task(&self, task_name: &str) -> Result<(), String> {
        use std::os::windows::process::CommandExt;
        let out = std::process::Command::new("schtasks.exe")
            .args(["/Change", "/TN", task_name, "/DISABLE"])
            .creation_flags(CREATE_NO_WINDOW)
            .output()
            .map_err(|e| format!("调用 schtasks 失败：{e}"))?;
        if !out.status.success() {
            // 若任务本来就不存在，视为已关闭
            if self.query_task_xml(task_name).is_none() {
                return Ok(());
            }
            let err = String::from_utf8_lossy(&out.stderr);
            return Err(format!("停用开机自启计划任务失败：{}", err.trim()));
        }
        Ok(())
    }
}
