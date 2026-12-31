#[path = "mcp/automation.rs"]
mod automation;
#[path = "mcp/catalog.rs"]
pub mod catalog;
#[path = "mcp/executor.rs"]
mod executor;
#[path = "mcp/host.rs"]
mod host;

pub use catalog::{
    TOOL_APPLY_WATERMARK, TOOL_CONVERT_FORMAT, TOOL_CONVERT_TIMELINE, TOOL_CREATE_PHOTO_LAYOUT,
    TOOL_GET_INGEST_STATUS, TOOL_PARSE_MEDIA, TOOL_SORT_MEDIA, TOOL_SPLIT_LUT, TOOL_UNDO_SORT,
    error_codes as mcp_error_codes, serialize_definitions,
};
pub use host::{
    McpSession, clear_if_owned, is_mcp_argument_present, resolve_config_directory,
    run_stdio as run_mcp_stdio, state_path as mcp_state_path, write_heartbeat,
};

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
    #[serde(default, alias = "pid")]
    pid: u32,
    #[serde(default, alias = "clientName")]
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
            "AI 客户端".to_string()
        } else {
            parsed.client_name
        };
        McpConnectionStatus::Connected { client_name: name }
    } else {
        McpConnectionStatus::Waiting
    }
}

pub fn build_mcp_json_config(exe_path: &str) -> String {
    let escaped = exe_path.replace('\\', "\\\\").replace('"', "\\\"");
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
        "# MediaTools MCP Skill (SKILL.md)\n\n本机入口：`\"{exe_path}\" --mcp`（需在 MediaTools「设置 → AI 访问」中开启开关）。\n\n## 内置 9 项工具\n1. `get_ingest_status` — 查询收卡台可移动存储卡、收卡根目录容量与外部工具就绪状态。\n2. `convert_format` — 音视频/图片/加密音乐的聚合格式转换（无损优先）。\n3. `sort_media` — 按后缀或横竖方向整理素材；默认 dryRun=true 仅预览，用户确认后才可执行。\n4. `undo_sort` — 撤销上一批整理，冲突项逐项跳过并报告。\n5. `parse_media` — 解析视频/图文分享链接（parse-video / flyparse），可选下载条目。\n6. `apply_watermark` — 使用透明 PNG 水印预设批量加印导出，不覆盖原图。\n7. `create_photo_layout` — 照片拼版（横向/纵向/网格/等高行）并导出成品。\n8. `split_lut` — 检查 .cube 网格尺寸或拆分导出颜色/光影 LUT。\n9. `convert_timeline` — 列出剪映草稿或转换为 DaVinci Resolve 时间线 XML。\n\n## 约束\n- `sort_media` 默认 `dryRun=true`，必须先向用户报告规划并获得确认后才可传 `dryRun=false`；AI 调用绝不删除原件。\n- 所有调用共用本机配置家（设置、预设、路径、外部工具），stdout 仅输出 JSON-RPC。\n- 外部工具缺失时返回 `missingTools` 而不崩溃；AI 访问开关关闭时所有工具调用返回 `AI_ACCESS_DISABLED`。\n"
    )
}
