use mt_platform::ShellOps;
use serde::Deserialize;
use std::path::Path;

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum McpConnectionStatus {
    Disabled,
    Waiting,
    Connected { client_name: String },
}

impl McpConnectionStatus {
    pub fn label(&self) -> String {
        match self {
            Self::Disabled => "已关闭".to_string(),
            Self::Waiting => "已开启 · 等待连接".to_string(),
            Self::Connected { client_name } => format!("已连接 · {client_name}"),
        }
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct McpStateFile {
    #[serde(default)]
    pid: u32,
    #[serde(default)]
    client_name: String,
}

pub fn read_mcp_status(
    enabled: bool,
    state_file: &Path,
    shell: &dyn ShellOps,
) -> McpConnectionStatus {
    if !enabled {
        return McpConnectionStatus::Disabled;
    }
    let Ok(text) = std::fs::read_to_string(state_file) else {
        return McpConnectionStatus::Waiting;
    };
    let Ok(parsed) = serde_json::from_str::<McpStateFile>(&text) else {
        return McpConnectionStatus::Waiting;
    };
    if parsed.pid > 0 && shell.is_process_alive(parsed.pid) {
        let name = if parsed.client_name.trim().is_empty() {
            "MCP 客户端".to_string()
        } else {
            parsed.client_name
        };
        McpConnectionStatus::Connected { client_name: name }
    } else {
        McpConnectionStatus::Waiting
    }
}

pub fn build_mcp_json_config(exe_path: &str) -> String {
    let escaped = exe_path.replace('\\', "\\\\");
    format!(
        "{{\n  \"mcpServers\": {{\n    \"mediatools\": {{\n      \"command\": \"{escaped}\",\n      \"args\": [\"--mcp\"]\n    }}\n  }}\n}}"
    )
}

pub fn build_mcp_cli_commands(exe_path: &str) -> String {
    format!(
        "# Claude Code\nclaude mcp add mediatools -- \"{exe_path}\" --mcp\n\n# Codex CLI\ncodex mcp add mediatools -- \"{exe_path}\" --mcp"
    )
}

pub fn build_ai_setup_prompt(exe_path: &str) -> String {
    format!(
        "请帮我把本机 MediaTools 接入为 MCP 工具（stdio 模式），可执行文件路径：\n\"{exe_path}\" --mcp\n\n标准配置片段：\n{}\n",
        build_mcp_json_config(exe_path)
    )
}

pub fn build_skill_markdown(exe_path: &str) -> String {
    format!(
        "# MediaTools MCP Skill (SKILL.md)\n\n本机入口：`\"{exe_path}\" --mcp`（需在 MediaTools「设置 → AI 访问」中开启开关）。\n\n## 内置 9 项工具\n1. `get_studio_status` — 查询设置、工具就绪态与运行任务。\n2. `scan_media_folder` — 扫描目录并识别横/竖/方/图片素材。\n3. `sort_media_folder` — 按方向与类型整理素材（支持预览与撤销）。\n4. `list_jianying_drafts` — 列出剪映草稿。\n5. `convert_jianying_draft` — 将剪映草稿转为 DaVinci Resolve 时间线。\n6. `parse_media_link` — 解析视频/图文链接（parse-video / flyparse）。\n7. `convert_media_format` — 音视频/图片/加密音乐无损优先格式转换。\n8. `create_photo_layout` — 多图拼接布局并导出。\n9. `apply_batch_watermark` — 批量应用水印预设。\n"
    )
}
