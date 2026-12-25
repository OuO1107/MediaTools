#nullable enable
using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace MediaTools.WinUI.Mcp;

/// <summary>内置 AI Skill 说明书与 Argus 风格 MCP 配置指令生成器。</summary>
internal static class McpSkillGuide
{
    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string ResolveExecutablePath()
    {
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath)
            && string.Equals(Path.GetFileName(processPath), "MediaTools.WinUI.exe", StringComparison.OrdinalIgnoreCase)
            && File.Exists(processPath))
        {
            return Path.GetFullPath(processPath);
        }

        string candidate = Path.Combine(AppContext.BaseDirectory, "MediaTools.WinUI.exe");
        if (File.Exists(candidate)) return Path.GetFullPath(candidate);

        if (!string.IsNullOrWhiteSpace(processPath))
            return Path.GetFullPath(processPath);

        return candidate;
    }

    public static string ResolveAppVersion()
    {
        string? info = typeof(McpSkillGuide).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }
        return typeof(McpSkillGuide).Assembly.GetName().Version?.ToString(3) ?? "1.0.115";
    }

    public static string BuildMcpJsonConfig(string? executablePath = null)
    {
        string exe = string.IsNullOrWhiteSpace(executablePath) ? ResolveExecutablePath() : executablePath.Trim();
        var doc = new
        {
            mcpServers = new
            {
                mediatools = new
                {
                    command = exe,
                    args = new[] { "--mcp" }
                }
            }
        };
        return JsonSerializer.Serialize(doc, PrettyJson);
    }

    public static string BuildClaudeCodeRegisterCommand(string? executablePath = null)
    {
        string exe = string.IsNullOrWhiteSpace(executablePath) ? ResolveExecutablePath() : executablePath.Trim();
        return $"claude mcp add mediatools -- \"{exe}\" --mcp";
    }

    public static string BuildCodexRegisterCommand(string? executablePath = null)
    {
        string exe = string.IsNullOrWhiteSpace(executablePath) ? ResolveExecutablePath() : executablePath.Trim();
        return $"codex mcp add mediatools -- \"{exe}\" --mcp";
    }

    public static string BuildCliRegisterCommands(string? executablePath = null)
    {
        string claude = BuildClaudeCodeRegisterCommand(executablePath);
        string codex = BuildCodexRegisterCommand(executablePath);
        return $"Claude Code：\n{claude}\n\nCodex：\n{codex}";
    }

    public static string BuildAiSetupPrompt(string? executablePath = null)
    {
        string exe = string.IsNullOrWhiteSpace(executablePath) ? ResolveExecutablePath() : executablePath.Trim();
        string json = BuildMcpJsonConfig(exe);
        string claude = BuildClaudeCodeRegisterCommand(exe);
        string codex = BuildCodexRegisterCommand(exe);
        var sb = new StringBuilder();
        sb.AppendLine("请帮我把本机 MediaTools 接入你的 MCP 工具列表（stdio 传输，无需启动图形界面）：");
        sb.AppendLine();
        sb.AppendLine("- 服务器名称：mediatools");
        sb.AppendLine($"- 可执行文件：{exe}");
        sb.AppendLine("- 启动参数：--mcp");
        sb.AppendLine("- 前提：已在 MediaTools「设置 → AI 访问」中开启“允许 AI 客户端访问”。");
        sb.AppendLine("- 安全提醒：开启后本机任何程序或用户都能通过 stdio 调用这些工具；不用时请关闭。");
        sb.AppendLine();
        sb.AppendLine("如果客户端支持 JSON 配置（如 Claude Desktop / Cursor / Windsurf / Antigravity / Orca），请写入以下配置：");
        sb.AppendLine("```json");
        sb.AppendLine(json);
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("Claude Code 使用这条命令：");
        sb.AppendLine("```bash");
        sb.AppendLine(claude);
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("Codex 使用这条命令：");
        sb.AppendLine("```bash");
        sb.AppendLine(codex);
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("接入完成后，请先调用 `get_ingest_status` 检查本机工具链就绪状态。");
        sb.AppendLine("本配置含本机程序路径；把它发给别人前，请先删除或替换本机路径，也不要附带 `settings.json`、登录态或预设文件。");
        return sb.ToString().TrimEnd();
    }

    public static string BuildSkillMarkdown(string? executablePath = null, string? version = null)
    {
        string exe = string.IsNullOrWhiteSpace(executablePath) ? ResolveExecutablePath() : executablePath.Trim();
        string ver = string.IsNullOrWhiteSpace(version) ? ResolveAppVersion() : version.Trim();
        string json = BuildMcpJsonConfig(exe);
        string claude = BuildClaudeCodeRegisterCommand(exe);
        string codex = BuildCodexRegisterCommand(exe);

        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.AppendLine("name: mediatools-mcp");
        sb.AppendLine("description: 通过本机 MediaTools MCP（stdio）执行素材整理与撤销、音视频/图片/加密音乐无损格式转换、媒体链接解析、批量水印、照片拼版、分离 LUT、剪映转达芬奇 XML 与收卡台状态查询。");
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine($"# MediaTools MCP 使用说明书（v{ver}）");
        sb.AppendLine();
        sb.AppendLine("## 1. 连接方式与共用配置");
        sb.AppendLine($"- 启动命令：`\"{exe}\" --mcp`（标准 stdio JSON-RPC 2.0，不弹界面窗）。");
        sb.AppendLine("- 访问开关：必须在 MediaTools「设置 → AI 访问」开启“允许 AI 客户端访问”；关闭时所有 `tools/call` 返回 `AI_ACCESS_DISABLED`。");
        sb.AppendLine("- 安全提醒：开关打开后，本机任何程序或用户都能通过同一 stdio 入口调用这些工具并访问共用配置；不用时请关闭。");
        sb.AppendLine("- 共用配置家：与桌面界面共用 `%APPDATA%\\MediaTools\\settings.json` 及同目录下的水印预设、照片拼版预设、解析登录态与外部工具路径。");
        sb.AppendLine("- 分享提醒：本说明书、CLI 命令和 JSON 配置都内嵌本机程序路径。导出、复制或发送给别人前，请删除或替换本机路径；不要外发 `settings.json`、解析登录态、水印/拼版预设或缓存。");
        sb.AppendLine("- 外部工具规则：缺少 `ffmpeg`、`ffprobe`、`方向识别模型` 或 `ONNX 推理库` 时，不私自联网下载；需要工具的任务会返回 `MISSING_TOOLS` 与 `missingTools`，请引导用户在「设置 → 外部工具」补齐。");
        sb.AppendLine("- 不开放的工具：老板键（全局热键/隐身窗口）等纯桌面交互功能不提供 MCP 工具。");
        sb.AppendLine();
        sb.AppendLine("Claude Code 注册命令：");
        sb.AppendLine("```bash");
        sb.AppendLine(claude);
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("Codex 注册命令：");
        sb.AppendLine("```bash");
        sb.AppendLine(codex);
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("其他客户端的通用 JSON 配置：");
        sb.AppendLine("```json");
        sb.AppendLine(json);
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("## 2. 统一返回结构、错误码与缺失工具");
        sb.AppendLine("所有工具均返回结构化 JSON（同时放在 MCP `content[0].text` 与 `structuredContent`）：");
        sb.AppendLine("- `ok` (`bool`)：`true` 表示完整成功；失败、被拒绝或部分成功均为 `false`（同时 MCP `isError` 为 `true`）。");
        sb.AppendLine("- `errorCode` (`string`, 可选)：机器可读错误码，完整清单见下表。");
        sb.AppendLine("- `parameter` (`string`, 可选)：`INVALID_ARGUMENT` 时直接点名出错参数。");
        sb.AppendLine("- `message` (`string`)：人类可读的结果摘要或失败原因。");
        sb.AppendLine("- `missingTools` (`array`, 可选)：固定形状 `{ id, shortName, displayName, impact, recordedPath }`；`recordedPath` 可能是 `null`。");
        sb.AppendLine();
        sb.AppendLine("### 实际错误码（以当前实现为准）");
        sb.AppendLine();
        foreach ((string code, string meaning) in McpErrorCodes.All)
            sb.AppendLine($"- `{code}`：{meaning}");
        sb.AppendLine();
        sb.AppendLine("`missingTools` 单项示例：");
        sb.AppendLine("```json");
        sb.AppendLine("{");
        sb.AppendLine("  \"id\": \"orientation-model\",");
        sb.AppendLine("  \"shortName\": \"方向识别模型\",");
        sb.AppendLine("  \"displayName\": \"方向识别模型\",");
        sb.AppendLine("  \"impact\": \"无法使用：图片与视频的自动横竖方向智能识别。\",");
        sb.AppendLine("  \"recordedPath\": null");
        sb.AppendLine("}");
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("## 3. 硬性流程与典型流程");
        sb.AppendLine();
        sb.AppendLine("### `sort_media` 硬性规则");
        sb.AppendLine("1. **必须先传 `dryRun: true`**（也是默认值），把目录、模式、计数和 `items` 规划完整报告给用户。");
        sb.AppendLine("2. **必须等用户明确确认后，才允许再次调用并传 `dryRun: false` 执行**；不得替用户确认，不得跳过预览直接执行。");
        sb.AppendLine("3. **AI 调用绝不删除原件**：服务端强制关闭“核验后删除原件”，不继承界面开关；即使界面打开该开关，MCP 整理也不会执行删除。");
        sb.AppendLine("4. 整理完成后报告实际落点、报告路径与 `manifestPath`；需要撤销时调用 `undo_sort`。");
        sb.AppendLine();
        sb.AppendLine("### 典型流程：查状态 → 预览 → 确认 → 执行 → 报输出路径");
        sb.AppendLine("1. 调 `get_ingest_status`，检查 `toolsReady` 与 `missingTools`；缺工具先告诉用户。");
        sb.AppendLine("2. 调 `sort_media`（`dryRun: true`），把规划、分类计数、待确认项和截断提示报告给用户。");
        sb.AppendLine("3. 等待用户明确确认；用户没有确认时停止，不改传 `dryRun: false`。");
        sb.AppendLine("4. 用户确认后，用相同参数再调 `sort_media`（`dryRun: false`）。");
        sb.AppendLine("5. 报告输出路径（`items[].targetPath`、`reportPath`、`markdownReportPath`、`manifestPath`）和实际成功/跳过数量。");
        sb.AppendLine("6. 用户要求恢复时，调 `undo_sort`（可省略 `manifestPath` 撤销上一批，也可显式传本次返回的路径），并报告恢复数、跳过项和跳过原因。");
        sb.AppendLine();
        sb.AppendLine("## 4. 九个工具逐项说明");

        sb.AppendLine();
        sb.AppendLine("### 4.1 `get_ingest_status`（收卡台状态与外部工具体检）");
        sb.AppendLine("- **用途**：查询可移动存储卡、默认收卡根目录容量，以及 5 个外部工具的就绪/缺失状态。");
        sb.AppendLine("- **参数**：`includeToolsStatus` (`boolean`, 可选，默认 `true`)。");
        sb.AppendLine("- **关键输出**：`cardCount`、`cards[]`、`destinationRoot`、`destination`、`ingestPreferences`、`toolsReady`、`missingTools[]`、`configDirectory`、`appVersion`。");
        sb.AppendLine("- **避坑**：首次对话先调用它确认工具链与目录。");
        sb.AppendLine("- **完整调用示例**：");
        sb.AppendLine("```json");
        sb.AppendLine("{");
        sb.AppendLine("  \"jsonrpc\": \"2.0\",");
        sb.AppendLine("  \"id\": 1,");
        sb.AppendLine("  \"method\": \"tools/call\",");
        sb.AppendLine("  \"params\": {");
        sb.AppendLine("    \"name\": \"get_ingest_status\",");
        sb.AppendLine("    \"arguments\": {");
        sb.AppendLine("      \"includeToolsStatus\": true");
        sb.AppendLine("    }");
        sb.AppendLine("  }");
        sb.AppendLine("}");
        sb.AppendLine("```");

        sb.AppendLine();
        sb.AppendLine("### 4.2 `convert_format`（聚合格式转换 · 无损优先）");
        sb.AppendLine("- **用途**：批量转换音频、视频、图片与加密音乐。原文件不动，同名自动加 `_1/_2` 不覆盖。");
        sb.AppendLine("- **参数**：`inputs` (`string[]`, 必填，至少 1 项)、`target`（可选，枚举：`flac/wav/mp3/aac/ogg`、`mkv/mp4/mov/webm`、`extract:flac/extract:wav/extract:mp3/extract:aac/extract:ogg`、`png/webp-lossless/webp/jpg`、`restore`）、`outputDirectory` (`string`, 可选)。");
        sb.AppendLine("- **关键输出**：`totalCount`、`succeededCount`、`failedCount`、`outputDirectories[]`、`results[]`、`missingInputs[]`。");
        sb.AppendLine("- **部分成功口径**：有任一失败时 `ok=false`，同时报告成功数、失败数、逐项 `results[]` 与 `missingInputs[]`。");
        sb.AppendLine("- **避坑**：需要 FFmpeg 的转换缺工具时提前返回 `MISSING_TOOLS`；加密音乐 `restore` 不依赖 FFmpeg。");
        sb.AppendLine("- **完整调用示例**：");
        sb.AppendLine("```json");
        sb.AppendLine("{");
        sb.AppendLine("  \"jsonrpc\": \"2.0\",");
        sb.AppendLine("  \"id\": 2,");
        sb.AppendLine("  \"method\": \"tools/call\",");
        sb.AppendLine("  \"params\": {");
        sb.AppendLine("    \"name\": \"convert_format\",");
        sb.AppendLine("    \"arguments\": {");
        sb.AppendLine("      \"inputs\": [\"D:/Photos/convert-in\"],");
        sb.AppendLine("      \"target\": \"png\",");
        sb.AppendLine("      \"outputDirectory\": \"D:/Output/convert\"");
        sb.AppendLine("    }");
        sb.AppendLine("  }");
        sb.AppendLine("}");
        sb.AppendLine("```");

        sb.AppendLine();
        sb.AppendLine("### 4.3 `sort_media`（素材整理）");
        sb.AppendLine("- **用途**：按后缀或横竖方向预览/执行整理；AI 调用永不删除原件；`mode` 可选 `extension`、`orientation_fast`、`orientation_accurate`。");
        sb.AppendLine("- **参数**：`directory` (`string`, 可选)、`mode` (`string`, 可选)、`dryRun` (`boolean`, 可选，默认 `true`)、`groupMode` (`integer`, 0..2)、`fixWrongRotation` (`boolean`, 可选)。");
        sb.AppendLine("- **关键输出**：`dryRun`、`requiresConfirmation`、`deleteOriginalsAfterVerify`（恒为 `false`）、`totalFiles`、`copied`、`skipped`、`reviewCount`、`counts`、`items[]`、`reportPath`、`manifestPath`/`undoRecordPath`、`nextStep`。");
        sb.AppendLine("- **避坑**：准确模式缺 `ffmpeg`、`ffprobe`、方向模型或 ONNX 推理库时直接返回 `MISSING_TOOLS` 并列出 `missingTools`，不会扫描或移动；必须先 `dryRun: true`，用户确认后才可 `dryRun: false`。");
        sb.AppendLine("- **完整调用示例（预览）**：");
        sb.AppendLine("```json");
        sb.AppendLine("{");
        sb.AppendLine("  \"jsonrpc\": \"2.0\",");
        sb.AppendLine("  \"id\": 3,");
        sb.AppendLine("  \"method\": \"tools/call\",");
        sb.AppendLine("  \"params\": {");
        sb.AppendLine("    \"name\": \"sort_media\",");
        sb.AppendLine("    \"arguments\": {");
        sb.AppendLine("      \"directory\": \"D:/Photos/sort-in\",");
        sb.AppendLine("      \"mode\": \"extension\",");
        sb.AppendLine("      \"dryRun\": true,");
        sb.AppendLine("      \"groupMode\": 1");
        sb.AppendLine("    }");
        sb.AppendLine("  }");
        sb.AppendLine("}");
        sb.AppendLine("```");

        sb.AppendLine();
        sb.AppendLine("### 4.4 `undo_sort`（撤销上一批整理）");
        sb.AppendLine("- **用途**：复用界面“一键撤销”机制撤销上一批整理；不覆盖、不删除冲突文件。");
        sb.AppendLine("- **参数**：`manifestPath` (`string`, 可选)；留空使用设置中记录的上一批整理。");
        sb.AppendLine("- **关键输出**：`manifestPath`、`operationSucceeded`、`restoredCount`、`skippedCount`、`rotationRestoredCount`、`skippedItems[]`、`canUndoAgain`。");
        sb.AppendLine("- **避坑**：原位置已有文件、目标已不存在、Pending 未确认动作会被拒绝或逐项跳过；部分跳过时 `ok=false`、`canUndoAgain` 可能为 `true`，处理后可按提示重试。");
        sb.AppendLine("- **完整调用示例**：");
        sb.AppendLine("```json");
        sb.AppendLine("{");
        sb.AppendLine("  \"jsonrpc\": \"2.0\",");
        sb.AppendLine("  \"id\": 4,");
        sb.AppendLine("  \"method\": \"tools/call\",");
        sb.AppendLine("  \"params\": {");
        sb.AppendLine("    \"name\": \"undo_sort\",");
        sb.AppendLine("    \"arguments\": {}");
        sb.AppendLine("  }");
        sb.AppendLine("}");
        sb.AppendLine("```");

        sb.AppendLine();
        sb.AppendLine("### 4.5 `parse_media`（媒体链接解析与可选下载）");
        sb.AppendLine("- **用途**：解析平台链接，返回标题、清晰度与直链，可选下载。");
        sb.AppendLine("- **参数**：`url` (`string`, 必填)、`download` (`boolean`, 可选，默认 `false`)、`downloadDirectory` (`string`, 可选)、`qualityIndex` (`integer`, 可选，`>= 0`，默认 0)。");
        sb.AppendLine("- **关键输出**：`title`、`mediaCount`、`mediaItems[]`、`downloadedPath`、`downloadStatus`。");
        sb.AppendLine("- **避坑**：需先登录媒体解析账号，未登录返回 `AUTH_REQUIRED`；下载时 `qualityIndex` 超出现有条目范围会返回 `INVALID_ARGUMENT`，不会静默钳制。");
        sb.AppendLine("- **完整调用示例**：");
        sb.AppendLine("```json");
        sb.AppendLine("{");
        sb.AppendLine("  \"jsonrpc\": \"2.0\",");
        sb.AppendLine("  \"id\": 5,");
        sb.AppendLine("  \"method\": \"tools/call\",");
        sb.AppendLine("  \"params\": {");
        sb.AppendLine("    \"name\": \"parse_media\",");
        sb.AppendLine("    \"arguments\": {");
        sb.AppendLine("      \"url\": \"https://example.com/video/123\",");
        sb.AppendLine("      \"download\": false,");
        sb.AppendLine("      \"qualityIndex\": 0");
        sb.AppendLine("    }");
        sb.AppendLine("  }");
        sb.AppendLine("}");
        sb.AppendLine("```");

        sb.AppendLine();
        sb.AppendLine("### 4.6 `apply_watermark`（批量水印）");
        sb.AppendLine("- **用途**：使用透明 PNG 水印预设批量合成水印，不覆盖原图。");
        sb.AppendLine("- **参数**：`inputs` (`string[]`, 必填)、`presetName` (`string`, 可选)、`outputDirectory` (`string`, 可选)、`outputFormat`（`original/jpg/png`）、`opacity`（`0.05..1.0`）。");
        sb.AppendLine("- **关键输出**：`presetName`、`totalCount`、`succeededCount`、`failedCount`、`outputs[]`、`failed[]`、`outputDirectories[]`；`failed` 每项为 `{ sourcePath, error }`。");
        sb.AppendLine("- **部分成功口径**：与 `convert_format` 一致，任一图片失败则 `ok=false`，同时报告成功数、失败数和逐张失败原因。");
        sb.AppendLine("- **避坑**：缺预设返回 `PRESET_NOT_FOUND`；全部因方向水印缺失而无法处理返回 `PRESET_SLOT_MISSING`。");
        sb.AppendLine("- **完整调用示例**：");
        sb.AppendLine("```json");
        sb.AppendLine("{");
        sb.AppendLine("  \"jsonrpc\": \"2.0\",");
        sb.AppendLine("  \"id\": 6,");
        sb.AppendLine("  \"method\": \"tools/call\",");
        sb.AppendLine("  \"params\": {");
        sb.AppendLine("    \"name\": \"apply_watermark\",");
        sb.AppendLine("    \"arguments\": {");
        sb.AppendLine("      \"inputs\": [\"D:/Photos/watermark-in\"],");
        sb.AppendLine("      \"presetName\": \"主水印\",");
        sb.AppendLine("      \"outputFormat\": \"png\",");
        sb.AppendLine("      \"opacity\": 0.8,");
        sb.AppendLine("      \"outputDirectory\": \"D:/Output/watermark\"");
        sb.AppendLine("    }");
        sb.AppendLine("  }");
        sb.AppendLine("}");
        sb.AppendLine("```");

        sb.AppendLine();
        sb.AppendLine("### 4.7 `create_photo_layout`（照片拼版）");
        sb.AppendLine("- **用途**：按 `horizontal/vertical/grid/justified` 排版导出拼图。");
        sb.AppendLine("- **参数**：`inputs` (`string[]`, 必填)、`mode`、`outputDirectory`、`format`（`jpg/png`）、`gap`（0..1000）、`rows`（0..2000）、`columns`（0..2000）、`outputWidth`（0..16000）、`maxSizeMb`（0.1..100）、`transparentBackground`、`useSavedWatermark`。");
        sb.AppendLine("- **关键输出**：`mode`、`photoCount`、`outputs[]`、`outputDirectory`。");
        sb.AppendLine("- **避坑**：PNG 超限且无法自动处理时返回 `PNG_SIZE_LIMIT_EXCEEDED`，可改 `format: \"jpg\"` 或提高不超过 100 的 `maxSizeMb`。");
        sb.AppendLine("- **完整调用示例**：");
        sb.AppendLine("```json");
        sb.AppendLine("{");
        sb.AppendLine("  \"jsonrpc\": \"2.0\",");
        sb.AppendLine("  \"id\": 7,");
        sb.AppendLine("  \"method\": \"tools/call\",");
        sb.AppendLine("  \"params\": {");
        sb.AppendLine("    \"name\": \"create_photo_layout\",");
        sb.AppendLine("    \"arguments\": {");
        sb.AppendLine("      \"inputs\": [\"D:/Photos/layout-in\"],");
        sb.AppendLine("      \"mode\": \"grid\",");
        sb.AppendLine("      \"format\": \"jpg\",");
        sb.AppendLine("      \"rows\": 2,");
        sb.AppendLine("      \"columns\": 3,");
        sb.AppendLine("      \"gap\": 8,");
        sb.AppendLine("      \"outputWidth\": 2400,");
        sb.AppendLine("      \"maxSizeMb\": 5,");
        sb.AppendLine("      \"outputDirectory\": \"D:/Output/layout\"");
        sb.AppendLine("    }");
        sb.AppendLine("  }");
        sb.AppendLine("}");
        sb.AppendLine("```");

        sb.AppendLine();
        sb.AppendLine("### 4.8 `split_lut`（分离 LUT · 颜色与光影独立拆解）");
        sb.AppendLine("- **用途**：检查 `.cube` 网格尺寸，或按 `all/color/light/original/rebuild` 拆解导出并做数值校验。");
        sb.AppendLine("- **参数**：`inputPath`（必填）、`action`（`inspect/export`）、`mode`、`outputPath`、`colorStrength`（0..200）、`lightStrength`（0..200）、`protect`（0..100）、`slogConservative`、`targetSize`（2..256）、`interpolation`（`tetrahedral/trilinear`）、`precision`（6/9/15）、`overwrite`。");
        sb.AppendLine("- **关键输出**：`title`、`sourceSize`、`outputSize`、`outputs[]`、`verifications[]`。");
        sb.AppendLine("- **避坑**：默认 `overwrite: false`；超范围数值会被 `INVALID_ARGUMENT` 点名拒绝，不会静默改值。");
        sb.AppendLine("- **完整调用示例**：");
        sb.AppendLine("```json");
        sb.AppendLine("{");
        sb.AppendLine("  \"jsonrpc\": \"2.0\",");
        sb.AppendLine("  \"id\": 8,");
        sb.AppendLine("  \"method\": \"tools/call\",");
        sb.AppendLine("  \"params\": {");
        sb.AppendLine("    \"name\": \"split_lut\",");
        sb.AppendLine("    \"arguments\": {");
        sb.AppendLine("      \"inputPath\": \"builtin:sony-slog3-rec709\",");
        sb.AppendLine("      \"action\": \"export\",");
        sb.AppendLine("      \"mode\": \"color\",");
        sb.AppendLine("      \"outputPath\": \"D:/Output/lut/color.cube\",");
        sb.AppendLine("      \"interpolation\": \"tetrahedral\",");
        sb.AppendLine("      \"precision\": 9");
        sb.AppendLine("    }");
        sb.AppendLine("  }");
        sb.AppendLine("}");
        sb.AppendLine("```");

        sb.AppendLine();
        sb.AppendLine("### 4.9 `convert_timeline`（剪映草稿转达芬奇 XML）");
        sb.AppendLine("- **用途**：列出剪映草稿，或把指定草稿转换为达芬奇 Resolve XML 与报告。");
        sb.AppendLine("- **参数**：`action`（`list_drafts/convert`）、`inputPath`、`outputDirectory`、`outputTypes`（`audio_df/audio_comp/video_df`）。");
        sb.AppendLine("- **关键输出**：列表模式返回 `draftRoot`、`projectCount`、`timelineCount`、`projects[]`；转换模式返回 `outputDirectory`、`finalXml`、`backupXml`、`summaryPath`、`report`、`missingTools[]`。");
        sb.AppendLine("- **避坑**：建议先 `list_drafts` 获取准确 `jsonPath`；缺 ffprobe 时返回 `missingTools`，文件/目录不存在分别返回 `FILE_NOT_FOUND` / `DRAFT_ROOT_NOT_FOUND`。");
        sb.AppendLine("- **完整调用示例**：");
        sb.AppendLine("```json");
        sb.AppendLine("{");
        sb.AppendLine("  \"jsonrpc\": \"2.0\",");
        sb.AppendLine("  \"id\": 9,");
        sb.AppendLine("  \"method\": \"tools/call\",");
        sb.AppendLine("  \"params\": {");
        sb.AppendLine("    \"name\": \"convert_timeline\",");
        sb.AppendLine("    \"arguments\": {");
        sb.AppendLine("      \"action\": \"convert\",");
        sb.AppendLine("      \"inputPath\": \"D:/Jianying/draft/draft_content.json\",");
        sb.AppendLine("      \"outputDirectory\": \"D:/Output/resolve\",");
        sb.AppendLine("      \"outputTypes\": \"audio_df\"");
        sb.AppendLine("    }");
        sb.AppendLine("  }");
        sb.AppendLine("}");
        sb.AppendLine("```");

        sb.AppendLine();
        sb.AppendLine("## 5. 常见注意事项");
        sb.AppendLine("1. **Windows 路径**：JSON 参数中用双反斜杠或正斜杠（如 `D:/Photos/shoot1`）。");
        sb.AppendLine("2. **不静默纠错**：未知/拼错参数、类型错误、枚举无效或数值超范围都会返回 `INVALID_ARGUMENT`，并带 `parameter` 点名；请修正后重试。");
        sb.AppendLine("3. **安全默认**：素材整理默认 `dryRun: true` 且 AI 调用永不删除原件；格式转换与水印不覆盖原文件；LUT 默认 `overwrite: false`。");
        sb.AppendLine("4. **实时生效**：界面里修改「AI 访问」开关或预设后，下一次 MCP 调用立即生效，无需重启 AI 客户端。");
        return sb.ToString().TrimEnd();
    }
}
