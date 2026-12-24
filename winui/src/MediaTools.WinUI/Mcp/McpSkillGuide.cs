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
        return typeof(McpSkillGuide).Assembly.GetName().Version?.ToString(3) ?? "1.0.110";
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

    public static string BuildCliRegisterCommand(string? executablePath = null)
    {
        string exe = string.IsNullOrWhiteSpace(executablePath) ? ResolveExecutablePath() : executablePath.Trim();
        return $"claude mcp add mediatools -- \"{exe}\" --mcp";
    }

    public static string BuildAiSetupPrompt(string? executablePath = null)
    {
        string exe = string.IsNullOrWhiteSpace(executablePath) ? ResolveExecutablePath() : executablePath.Trim();
        string json = BuildMcpJsonConfig(exe);
        string cli = BuildCliRegisterCommand(exe);
        var sb = new StringBuilder();
        sb.AppendLine("请帮我把本机 MediaTools 接入你的 MCP 工具列表（stdio 传输，无需启动图形界面）：");
        sb.AppendLine();
        sb.AppendLine($"- 服务器名称：mediatools");
        sb.AppendLine($"- 可执行文件：{exe}");
        sb.AppendLine("- 启动参数：--mcp");
        sb.AppendLine("- 前提：已在 MediaTools「设置 → AI 访问」中开启“允许 AI 客户端访问”。");
        sb.AppendLine();
        sb.AppendLine("如果你的客户端支持 JSON 配置（如 Claude Desktop / Cursor / Windsurf / Antigravity / Orca），请写入以下配置：");
        sb.AppendLine("```json");
        sb.AppendLine(json);
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("如果你的客户端支持 CLI 注册（如 Claude Code / Codex），可直接执行：");
        sb.AppendLine("```bash");
        sb.AppendLine(cli);
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("接入完成后，请先调用 `get_ingest_status` 检查本机工具链就绪状态。");
        return sb.ToString().TrimEnd();
    }

    public static string BuildSkillMarkdown(string? executablePath = null, string? version = null)
    {
        string exe = string.IsNullOrWhiteSpace(executablePath) ? ResolveExecutablePath() : executablePath.Trim();
        string ver = string.IsNullOrWhiteSpace(version) ? ResolveAppVersion() : version.Trim();
        string json = BuildMcpJsonConfig(exe);

        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.AppendLine("name: mediatools-mcp");
        sb.AppendLine("description: 通过本机 MediaTools MCP（stdio）执行素材整理、音视频/图片/加密音乐无损格式转换、媒体链接解析、批量水印、照片拼版、分离 LUT、剪映转达芬奇 XML 与收卡台状态查询。");
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine($"# MediaTools MCP 使用说明书（v{ver}）");
        sb.AppendLine();
        sb.AppendLine("## 1. 连接方式与共用配置");
        sb.AppendLine($"- 启动命令：`\"{exe}\" --mcp`（标准 stdio JSON-RPC 2.0，不弹界面窗）。");
        sb.AppendLine("- 访问开关：必须在 MediaTools「设置 → AI 访问」开启“允许 AI 客户端访问”；关闭时所有 `tools/call` 会返回 `AI_ACCESS_DISABLED` 拒绝执行。");
        sb.AppendLine("- 共用配置家：与桌面界面共用 `%APPDATA%\\MediaTools\\settings.json` 及同目录下的水印预设、照片拼版预设、解析登录态与外部工具路径；你在界面里配好的目录、预设和工具，MCP 调用直接生效。");
        sb.AppendLine("- 外部工具规则：如果 `ffmpeg`、`ffprobe`、`方向识别模型` 或 `ONNX 推理库` 尚未下载，工具不会崩溃，也不会私自联网下载，而是返回 `missingTools` 数组与受影响功能说明，请引导用户在「设置 → 外部工具」按需下载。");
        sb.AppendLine("- 不开放的工具：老板键（全局热键/隐身窗口）等纯桌面交互功能不提供 MCP 工具。");
        sb.AppendLine();
        sb.AppendLine("```json");
        sb.AppendLine(json);
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("## 2. 统一返回结构（如何读输出）");
        sb.AppendLine("所有工具均返回结构化 JSON（同时放在 MCP `content[0].text` 与 `structuredContent`）：");
        sb.AppendLine("- `ok` (`bool`)：`true` 表示执行成功，`false` 表示失败或被拒绝（同时 MCP `isError` 为 `true`）。");
        sb.AppendLine("- `errorCode` (`string`, 可选)：常见值 `AI_ACCESS_DISABLED`、`MISSING_TOOLS`、`INVALID_ARGS`、`PRESET_NOT_READY`、`AUTH_REQUIRED`、`EXECUTION_FAILED`。");
        sb.AppendLine("- `message` (`string`)：人类可读的结果摘要或真实失败原因（绝不假装成功）。");
        sb.AppendLine("- `missingTools` (`array`, 可选)：缺失工具的 `{ id, name, impact }` 列表。");
        sb.AppendLine("- 其余字段：按工具返回 `outputs` / `outputPath` / `outputDirectory` / 计数统计等。");
        sb.AppendLine();
        sb.AppendLine("## 3. 八个工具逐项说明");
        sb.AppendLine();

        sb.AppendLine("### 3.1 `get_ingest_status`（收卡台状态与外部工具体检）");
        sb.AppendLine("- **用途**：查询当前已插入的可移动存储卡（盘符、卷标、总容量、已用比例）、收卡默认根目录剩余空间，以及 5 个外部工具的就绪/缺失状态。");
        sb.AppendLine("- **参数**：");
        sb.AppendLine("  - `includeToolsStatus` (`bool`, 可选，默认 `true`)：是否一并返回外部工具缺失清单。");
        sb.AppendLine("- **关键输出**：`cardCount`、`cards[]`、`destinationRoot`、`destination`（含 `availableBytes`/`availableGiB`）、`ingestPreferences`、`toolsReady`、`missingTools[]`、`configDirectory`、`appVersion`。");
        sb.AppendLine("- **建议**：首次对话先调用它确认本机工具链与目录是否就绪。");
        sb.AppendLine();

        sb.AppendLine("### 3.2 `convert_format`（聚合格式转换 · 无损优先）");
        sb.AppendLine("- **用途**：批量转换音频（MP3/WAV/FLAC/AAC/OGG）、视频（MP4/MOV/MKV/WebM 及提取音频 `extract:mp3`/`extract:flac`）、图片（JPG/PNG/WebP 无损/有损）以及加密音乐（网易云 NCM、QQ QMC/MFLAC/MGG/TKM/TM、酷狗 KGM/VPR/KGMA/KGG、酷我 KWM 原样无损还原）。原文件永不改动，同名自动加 `_1/_2` 后缀不覆盖。");
        sb.AppendLine("- **参数**：");
        sb.AppendLine("  - `inputs` (`string[]`, **必填**)：文件或整文件夹路径列表。");
        sb.AppendLine("  - `target` (`string`, 可选)：留空时按无损优先与界面偏好自动选择；可选值 `flac`/`wav`/`mp3`/`aac`/`ogg`、`mp4`/`mov`/`mkv`/`webm`/`extract:mp3`/`extract:flac`、`png`/`webp-lossless`/`webp`/`jpg`、`restore`。");
        sb.AppendLine("  - `outputDirectory` (`string`, 可选)：自定义输出目录；留空时沿用界面已保存目录，再空则输出到各原文件所在目录。");
        sb.AppendLine("- **关键输出**：`totalCount`、`succeededCount`、`failedCount`、`outputDirectories[]`、`results[]`（每项含 `sourcePath`、`outputPath`、`targetId`、`isLossless`、`usedTranscode`、`ok`、`summary`、`error`）。");
        sb.AppendLine("- **避坑**：加密音乐 `restore` 模式不依赖 FFmpeg；音视频与图片转换需要 FFmpeg。酷狗 KGG 需本机已登录酷狗或存在 `KGMusicV3.db`，解不出时会如实返回失败原因。");
        sb.AppendLine();

        sb.AppendLine("### 3.3 `sort_media`（素材整理）");
        sb.AppendLine("- **用途**：对指定目录的视频/图片/RAW 素材按后缀或横竖方向（快速/ONNX 准确模式）预览或执行归类整理。");
        sb.AppendLine("- **参数**：");
        sb.AppendLine("  - `directory` (`string`, 可选)：目标素材文件夹；留空则使用界面上次记住的目录。");
        sb.AppendLine("  - `mode` (`string`, 可选)：`extension`（按后缀）、`orientation_fast`（按方向·快速）、`orientation_accurate`（按方向·准确 ONNX）；留空沿用界面设置。");
        sb.AppendLine("  - `dryRun` (`bool`, 可选，**默认 `true`**)：默认仅预览规划并出报告，确认无误后再传 `dryRun: false` 真正移动文件。");
        sb.AppendLine("  - `groupMode` (`int`, 可选 `0|1|2`)、`fixWrongRotation` (`bool`, 可选)。");
        sb.AppendLine("- **关键输出**：`totalFiles`、`copied`、`skipped`、`reviewCount`、`counts`、`reportPath`、`markdownReportPath`、`manifestPath`。");
        sb.AppendLine("- **避坑**：默认 `dryRun: true` 防止误移动大量素材；`orientation_accurate` 需要已下载方向识别模型与 ONNX 推理库。");
        sb.AppendLine();

        sb.AppendLine("### 3.4 `parse_media`（媒体链接解析与可选下载）");
        sb.AppendLine("- **用途**：解析主流平台链接，返回标题、清晰度列表与直链，可选直接下载到本地。");
        sb.AppendLine("- **参数**：");
        sb.AppendLine("  - `url` (`string`, **必填**)：链接或含链接的分享文案。");
        sb.AppendLine("  - `download` (`bool`, 可选，默认 `false`)：设为 `true` 时下载选定清晰度条目。");
        sb.AppendLine("  - `downloadDirectory` (`string`, 可选)：留空沿用解析页已保存下载目录。");
        sb.AppendLine("  - `qualityIndex` (`int`, 可选，默认 `0` 即最高画质)。");
        sb.AppendLine("- **关键输出**：`title`、`mediaCount`、`mediaItems[]`（`name`/`type`/`quality`/`url`）、`downloadedPath`、`downloadStatus`、`usedImageFallback`。");
        sb.AppendLine("- **避坑**：需先在 MediaTools「设置 → 媒体解析账号」登录；未登录时返回 `AUTH_REQUIRED`。");
        sb.AppendLine();

        sb.AppendLine("### 3.5 `apply_watermark`（批量水印）");
        sb.AppendLine("- **用途**：使用界面里已配置好的透明 PNG 水印预设（自动区分横版/竖版图片），批量无损合成水印并导出。");
        sb.AppendLine("- **参数**：");
        sb.AppendLine("  - `inputs` (`string[]`, **必填**)：图片或文件夹路径列表。");
        sb.AppendLine("  - `presetName` (`string`, 可选)：指定预设名；留空使用当前启用预设。");
        sb.AppendLine("  - `outputDirectory` (`string`, 可选)：自定义输出目录；留空沿用界面设置（默认原目录下 `水印` 文件夹）。");
        sb.AppendLine("  - `outputFormat` (`string`, 可选)：`original` | `jpg` | `png`。");
        sb.AppendLine("  - `opacity` (`number`, 可选 `0.05..1.0`)。");
        sb.AppendLine("- **关键输出**：`presetName`、`processedCount`、`outputs[]`（`sourcePath`/`outputPath`）、`outputDirectories[]`。");
        sb.AppendLine("- **避坑**：若队列同时包含横图和竖图，所选预设需在水印页分别导入横版与竖版透明 PNG，否则报 `PRESET_SLOT_MISSING`；未创建预设时返回 `PRESET_NOT_FOUND`。");
        sb.AppendLine();

        sb.AppendLine("### 3.6 `create_photo_layout`（照片拼版）");
        sb.AppendLine("- **用途**：将多张照片按横向、纵向、网格或等高行自动排版并导出成品拼图（可沿用拼版页保存的水印、PPI、单张体积上限与格式偏好）。");
        sb.AppendLine("- **参数**：");
        sb.AppendLine("  - `inputs` (`string[]`, **必填**)：图片文件或目录路径列表。");
        sb.AppendLine("  - `mode` (`string`, 可选)：`horizontal` | `vertical` | `grid` | `justified`；留空沿用拼版页上次模式。");
        sb.AppendLine("  - `outputDirectory` (`string`, 可选)：留空默认 `<首图所在目录>\\拼版输出`。");
        sb.AppendLine("  - `format` (`string`, 可选)：`jpg` | `png`；可选 `gap`、`rows`、`columns`、`outputWidth`、`maxSizeMb`、`transparentBackground`、`useSavedWatermark`（默认 `true`）。");
        sb.AppendLine("- **关键输出**：`mode`、`photoCount`、`outputs[]`、`outputDirectory`。");
        sb.AppendLine("- **避坑**：PNG 超出体积上限时不会静默覆盖或降质，会明确返回超限原因，可改 `format: \"jpg\"` 或调高 `maxSizeMb`。");
        sb.AppendLine();

        sb.AppendLine("### 3.7 `split_lut`（分离 LUT · 颜色与光影独立拆解）");
        sb.AppendLine("- **用途**：检查 `.cube` 网格尺寸，或将 LUT 按 `color`（纯色彩）、`light`（纯影调）、`original`、`rebuild` 或 `all` 拆解导出，并支持高精度重采样（如 33³ → 65³）。");
        sb.AppendLine("- **参数**：");
        sb.AppendLine("  - `inputPath` (`string`, **必填**)：`.cube` 文件路径，或内置 `builtin:sony-slog3-rec709` / `builtin:sony-slog3-lc709`。");
        sb.AppendLine("  - `action` (`string`, 可选)：`export`（默认）或 `inspect`（只读检测网格尺寸）。");
        sb.AppendLine("  - `mode` (`string`, 可选)：`all`（默认）| `color` | `light` | `original` | `rebuild`。");
        sb.AppendLine("  - `outputPath` (`string`, 可选)：`mode=all` 时为输出目录，单模式时为 `.cube` 文件路径；留空默认输出到源文件所在目录。");
        sb.AppendLine("  - `colorStrength` (`0..200`, 默认 `100`)、`lightStrength` (`0..200`, 默认 `100`)、`protect` (`0..100`, 默认 `0`)、`slogConservative` (`bool`)、`targetSize` (`int`, `2..256`)、`interpolation` (`tetrahedral`|`trilinear`)、`precision` (`6|9|15`)、`overwrite` (`bool`, 默认 `false`)。");
        sb.AppendLine("- **关键输出**：`title`、`sourceSize`、`outputSize`、`outputs[]`、`verifications[]`。");
        sb.AppendLine("- **避坑**：默认 `overwrite: false` 不覆盖已有 `.cube`；传 `targetSize` 重采样时结果文件会附带数值误差校验记录。");
        sb.AppendLine();

        sb.AppendLine("### 3.8 `convert_timeline`（时间线转换 · 剪映草稿转达芬奇 XML）");
        sb.AppendLine("- **用途**：列出本机剪映草稿，或将指定剪映草稿转换为达芬奇 Resolve 可导入的 XML 与报告。");
        sb.AppendLine("- **参数**：");
        sb.AppendLine("  - `action` (`string`, 可选)：`list_drafts`（扫描草稿列表）或 `convert`（执行转换）；未传 `inputPath` 时默认 `list_drafts`。");
        sb.AppendLine("  - `inputPath` (`string`, 可选)：草稿文件夹或 `draft_content.json` / `draft_info.json` 路径。");
        sb.AppendLine("  - `outputDirectory` (`string`, 可选)：留空沿用时间线页已保存输出目录，再空则输出到草稿目录。");
        sb.AppendLine("  - `outputTypes` (`string`, 可选)：`audio_df` | `audio_comp` | `video_df`。");
        sb.AppendLine("- **关键输出**：列表模式返回 `draftRoot`、`projectCount`、`timelineCount`、`projects[]`；转换模式返回 `outputDirectory`、`finalXml`、`backupXml`、`summaryPath`、`report`、`missingTools[]`。");
        sb.AppendLine("- **避坑**：加密草稿依赖本机已安装剪映的 `videoeditor.dll`（由独立短生命周期解密子进程调用）；建议先用 `list_drafts` 拿到准确 `jsonPath` 再调用 `convert`。");
        sb.AppendLine();

        sb.AppendLine("## 4. 常见注意事项");
        sb.AppendLine("1. **Windows 路径**：JSON 参数中请使用双反斜杠（如 `D:\\\\Photos\\\\shoot1`）或正斜杠（`D:/Photos/shoot1`）。");
        sb.AppendLine("2. **安全默认**：素材整理默认 `dryRun: true`，格式转换与水印永不覆盖原文件，LUT 默认 `overwrite: false`。");
        sb.AppendLine("3. **实时生效**：在界面里修改「AI 访问」开关或任意预设后，下一次 MCP 调用立即生效，无需重启 AI 客户端。");
        return sb.ToString().TrimEnd();
    }
}
