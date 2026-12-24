#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.WinUI.Ingest;
using MediaTools.WinUI.Mcp;
using MediaTools.WinUI.Pages;
using MediaTools.WinUI.Settings;

internal static class McpSelfTest
{
    private static int _passed;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + message);
        Console.WriteLine("通过：" + message);
        _passed++;
    }

    public static async Task<int> Main(string[] args)
    {
        string repoRoot = args.Length >= 1 && Directory.Exists(args[0]) ? Path.GetFullPath(args[0]) : FindRepoRoot();
        string workDir = args.Length >= 2
            ? Path.GetFullPath(args[1])
            : Path.Combine(Path.GetTempPath(), "mt-mcp-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        string? ffmpegPath = args.Length >= 3 && File.Exists(args[2]) ? Path.GetFullPath(args[2]) : FindOnPath("ffmpeg.exe");
        string? ffprobePath = args.Length >= 4 && File.Exists(args[3]) ? Path.GetFullPath(args[3]) : FindOnPath("ffprobe.exe");

        Directory.CreateDirectory(workDir);
        string configDir = Path.Combine(workDir, "config");
        Directory.CreateDirectory(configDir);

        await TestProtocolHandshakeAndToolListAsync(configDir);
        await TestAccessGateToggleAsync(configDir);
        await TestRealToolsCallsAsync(configDir, workDir, ffmpegPath, ffprobePath);
        await TestStdioLoopEndToEndAsync(configDir);
        TestSkillGuideAndConfigGenerators();
        TestQuickJumpNavResolver();
        TestStaticContracts(repoRoot);

        Console.WriteLine($"MCP_SELFTEST_OK ({_passed} assertions PASS)");
        return 0;
    }

    private static async Task TestProtocolHandshakeAndToolListAsync(string configDir)
    {
        var store = new JsonSettingsStore(configDir);
        store.Save(new WinUiSettings()); // 默认 AiAccess.Enabled == false

        var executor = new McpToolExecutor(configDir);
        var session = new McpServerSession(configDir, executor.ExecuteAsync, appVersion: "1.0.110");

        // 1. initialize
        JsonNode? initResp = await session.HandleMessageAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2024-11-05\",\"clientInfo\":{\"name\":\"TestClient\",\"version\":\"1.0\"}}}");
        Check(initResp is JsonObject, "initialize 返回有效 JSON-RPC 对象");
        Check(initResp!["result"]?["protocolVersion"]?.GetValue<string>() == "2024-11-05", "initialize 协商协议版本 2024-11-05");
        Check(initResp["result"]?["serverInfo"]?["name"]?.GetValue<string>() == "mediatools", "serverInfo.name 为 mediatools");

        // 2. notifications/initialized 不回包
        JsonNode? notifResp = await session.HandleMessageAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
        Check(notifResp is null, "JSON-RPC 通知不产生回包");

        // 3. ping
        JsonNode? pingResp = await session.HandleMessageAsync("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"ping\"}");
        Check(pingResp?["result"] is JsonObject, "ping 返回空结果对象");

        // 4. tools/list 枚举全部 8 项工具且不含老板键
        JsonNode? listResp = await session.HandleMessageAsync("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/list\"}");
        JsonArray? tools = listResp?["result"]?["tools"] as JsonArray;
        Check(tools is not null && tools.Count == 8, $"tools/list 枚举 8 个业务工具（实际 {tools?.Count}）");

        var names = tools!.Select(t => t?["name"]?.GetValue<string>() ?? "").ToHashSet(StringComparer.Ordinal);
        string[] expected =
        {
            "get_ingest_status", "convert_format", "sort_media", "parse_media",
            "apply_watermark", "create_photo_layout", "split_lut", "convert_timeline"
        };
        foreach (string name in expected)
            Check(names.Contains(name), $"工具清单包含 {name}");
        Check(!names.Any(n => n.Contains("boss", StringComparison.OrdinalIgnoreCase)), "老板键等纯桌面交互未暴露为 MCP 工具");
        Check(tools!.All(t => t?["inputSchema"]?["type"]?.GetValue<string>() == "object"
            && !string.IsNullOrWhiteSpace(t?["description"]?.GetValue<string>())),
            "每个工具均具备合法 object inputSchema 与中文说明");

        // 5. 心跳信标读写
        McpPresenceTracker.WriteHeartbeat(configDir, "TestClient");
        McpConnectionState state = McpPresenceTracker.ReadState(configDir);
        Check(state.IsConnected && state.ActivePid == Environment.ProcessId && state.ClientName == "TestClient",
            "McpPresenceTracker 正确识别本进程活跃连接");
        McpPresenceTracker.ClearIfOwned(configDir);
        Check(!McpPresenceTracker.ReadState(configDir).IsConnected, "退出清理信标后连接状态恢复未连接");
    }

    private static async Task TestAccessGateToggleAsync(string configDir)
    {
        var store = new JsonSettingsStore(configDir);
        var settings = new WinUiSettings();
        settings.AiAccess.Enabled = false;
        store.Save(settings);

        var executor = new McpToolExecutor(configDir);
        var session = new McpServerSession(configDir, executor.ExecuteAsync, appVersion: "1.0.110");

        // 开关关闭时调用任何工具都必须明确拒绝
        JsonNode? denied = await session.HandleMessageAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":10,\"method\":\"tools/call\",\"params\":{\"name\":\"get_ingest_status\",\"arguments\":{}}}");
        Check(denied?["result"]?["isError"]?.GetValue<bool>() == true, "AI 访问开关关闭时 tools/call 标记 isError=true");
        JsonObject? sc = denied?["result"]?["structuredContent"] as JsonObject;
        Check(sc?["ok"]?.GetValue<bool>() == false
            && sc?["errorCode"]?.GetValue<string>() == "AI_ACCESS_DISABLED",
            "AI 访问开关关闭时返回 AI_ACCESS_DISABLED 结构化拒绝");

        // 未知工具返回标准 JSON-RPC -32602 错误
        JsonNode? unknown = await session.HandleMessageAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":11,\"method\":\"tools/call\",\"params\":{\"name\":\"non_existent_tool\",\"arguments\":{}}}");
        Check(unknown?["error"]?["code"]?.GetValue<int>() == -32602, "未知工具返回 JSON-RPC -32602");
    }

    private static async Task TestRealToolsCallsAsync(string configDir, string workDir, string? ffmpegPath, string? ffprobePath)
    {
        var store = new JsonSettingsStore(configDir);
        string ingestDest = Path.Combine(workDir, "ingest-dest");
        Directory.CreateDirectory(ingestDest);

        var settings = new WinUiSettings();
        settings.AiAccess.Enabled = true;
        settings.Workspace.IngestDestinationRoot = ingestDest;
        if (!string.IsNullOrWhiteSpace(ffmpegPath)) settings.Tools.FfmpegPath = ffmpegPath;
        if (!string.IsNullOrWhiteSpace(ffprobePath)) settings.Tools.FfprobePath = ffprobePath;
        store.Save(settings);

        var fakeCards = new List<RemovableCard>
        {
            new("E:\\", "SONY_CARD", 64L * 1024 * 1024 * 1024, 24L * 1024 * 1024 * 1024)
        };
        var executor = new McpToolExecutor(configDir, getRemovableDrives: () => fakeCards);
        var session = new McpServerSession(configDir, executor.ExecuteAsync, appVersion: "1.0.110");

        // 1. 真调用 get_ingest_status
        JsonNode? ingestResp = await session.HandleMessageAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":20,\"method\":\"tools/call\",\"params\":{\"name\":\"get_ingest_status\",\"arguments\":{\"includeToolsStatus\":true}}}");
        Check(ingestResp?["result"]?["isError"]?.GetValue<bool>() == false, "get_ingest_status 调用成功");
        JsonObject ingestData = (ingestResp!["result"]!["structuredContent"] as JsonObject)!;
        Check(ingestData["ok"]?.GetValue<bool>() == true
            && ingestData["cardCount"]?.GetValue<int>() == 1
            && ingestData["destinationRoot"]?.GetValue<string>() == ingestDest
            && ingestData["configDirectory"]?.GetValue<string>() == configDir
            && ingestData["missingTools"] is JsonArray,
            "get_ingest_status 返回完整结构化存储卡、目录与工具状态");

        // 2. 真调用 convert_format（合成 NCM -> FLAC 原样无损还原，且若本机有 FFmpeg 再真转 WAV -> FLAC）
        string convertIn = Path.Combine(workDir, "conv-in");
        string convertOut = Path.Combine(workDir, "conv-out");
        Directory.CreateDirectory(convertIn);
        Directory.CreateDirectory(convertOut);

        string ncmFile = Path.Combine(convertIn, "sample.ncm");
        byte[] fakeFlacPayload = CreateFakeFlacPayload();
        File.WriteAllBytes(ncmFile, BuildSyntheticNcm(fakeFlacPayload));

        var convertInputs = new JsonArray { ncmFile };
        if (!string.IsNullOrWhiteSpace(ffmpegPath))
        {
            string wavFile = Path.Combine(convertIn, "tone.wav");
            WriteMinimalPcmWav(wavFile);
            convertInputs.Add(wavFile);
        }

        var convReq = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 21,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "convert_format",
                ["arguments"] = new JsonObject
                {
                    ["inputs"] = convertInputs,
                    ["outputDirectory"] = convertOut
                }
            }
        };
        JsonNode? convResp = await session.HandleMessageAsync(convReq.ToJsonString());
        Check(convResp?["result"]?["isError"]?.GetValue<bool>() == false, "convert_format 真调用成功");
        JsonObject convData = (convResp!["result"]!["structuredContent"] as JsonObject)!;
        int expectedCount = !string.IsNullOrWhiteSpace(ffmpegPath) ? 2 : 1;
        Check(convData["ok"]?.GetValue<bool>() == true
            && convData["succeededCount"]?.GetValue<int>() == expectedCount
            && convData["failedCount"]?.GetValue<int>() == 0,
            $"convert_format 成功转换 {expectedCount} 项（NCM 无损还原" + (expectedCount == 2 ? " + WAV→FLAC 真实 FFmpeg 转码" : "") + "）");
        JsonArray convResults = (convData["results"] as JsonArray)!;
        foreach (JsonNode? item in convResults)
        {
            string outPath = item?["outputPath"]?.GetValue<string>() ?? "";
            Check(File.Exists(outPath) && new FileInfo(outPath).Length > 0 && item?["isLossless"]?.GetValue<bool>() == true,
                $"转换产物真实落盘且无损标记正确：{Path.GetFileName(outPath)}");
        }
        Check((convData["outputDirectories"] as JsonArray)?.Count == 1, "convert_format 返回准确的输出目录清单");

        // 3. 验证缺少 FFmpeg 时按规矩报 MISSING_TOOLS 不崩溃
        string noFfmpegConfig = Path.Combine(workDir, "config-no-ffmpeg");
        Directory.CreateDirectory(noFfmpegConfig);
        var noFfmpegSettings = new WinUiSettings();
        noFfmpegSettings.AiAccess.Enabled = true;
        new JsonSettingsStore(noFfmpegConfig).Save(noFfmpegSettings);
        var noFfmpegExecutor = new McpToolExecutor(noFfmpegConfig, resolveToolPath: (_, _) => null);
        var noFfmpegSession = new McpServerSession(noFfmpegConfig, noFfmpegExecutor.ExecuteAsync, appVersion: "1.0.110");

        string wavOnly = Path.Combine(convertIn, "missing-ff-test.wav");
        WriteMinimalPcmWav(wavOnly);
        var missingReq = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 22,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "convert_format",
                ["arguments"] = new JsonObject
                {
                    ["inputs"] = new JsonArray { wavOnly },
                    ["target"] = "flac"
                }
            }
        };
        JsonNode? missingResp = await noFfmpegSession.HandleMessageAsync(missingReq.ToJsonString());
        JsonObject? missingData = missingResp?["result"]?["structuredContent"] as JsonObject;
        Check(missingResp?["result"]?["isError"]?.GetValue<bool>() == true
            && missingData?["errorCode"]?.GetValue<string>() == "MISSING_TOOLS"
            && (missingData?["missingTools"] as JsonArray)?.Count == 1
            && missingData?["missingTools"]?[0]?["id"]?.GetValue<string>() == "ffmpeg",
            "FFmpeg 缺失时返回结构化 MISSING_TOOLS 与影响说明且不崩溃");

        // 4. 真调用 split_lut（inspect + export）
        string lutDir = Path.Combine(workDir, "lut-work");
        Directory.CreateDirectory(lutDir);
        string cubePath = Path.Combine(lutDir, "identity.cube");
        File.WriteAllText(cubePath, "TITLE \"Identity\"\nLUT_3D_SIZE 2\n0 0 0\n1 0 0\n0 1 0\n1 1 0\n0 0 1\n1 0 1\n0 1 1\n1 1 1\n");
        var lutInspectReq = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 23,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "split_lut",
                ["arguments"] = new JsonObject { ["inputPath"] = cubePath, ["action"] = "inspect" }
            }
        };
        JsonNode? lutInspectResp = await session.HandleMessageAsync(lutInspectReq.ToJsonString());
        JsonObject? lutInspectData = lutInspectResp?["result"]?["structuredContent"] as JsonObject;
        Check(lutInspectData?["ok"]?.GetValue<bool>() == true && lutInspectData?["sourceSize"]?.GetValue<int>() == 2,
            "split_lut inspect 返回正确网格尺寸 2");

        string lutOutDir = Path.Combine(lutDir, "exported");
        var lutExportReq = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 24,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "split_lut",
                ["arguments"] = new JsonObject
                {
                    ["inputPath"] = cubePath,
                    ["action"] = "export",
                    ["mode"] = "color",
                    ["outputPath"] = Path.Combine(lutOutDir, "out_color.cube"),
                    ["precision"] = 6
                }
            }
        };
        JsonNode? lutExportResp = await session.HandleMessageAsync(lutExportReq.ToJsonString());
        JsonObject? lutExportData = lutExportResp?["result"]?["structuredContent"] as JsonObject;
        Check(lutExportData?["ok"]?.GetValue<bool>() == true
            && File.Exists(Path.Combine(lutOutDir, "out_color.cube")),
            "split_lut export 真导出 .cube 成功并校验通过");

        // 5. 真调用 sort_media（dryRun=true 仅预览不移动）
        string sortDir = Path.Combine(workDir, "sort-sample");
        Directory.CreateDirectory(sortDir);
        string sortImg = Path.Combine(sortDir, "a.jpg");
        File.WriteAllBytes(sortImg, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
        var sortReq = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 25,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "sort_media",
                ["arguments"] = new JsonObject
                {
                    ["directory"] = sortDir,
                    ["mode"] = "extension",
                    ["dryRun"] = true
                }
            }
        };
        JsonNode? sortResp = await session.HandleMessageAsync(sortReq.ToJsonString());
        JsonObject? sortData = sortResp?["result"]?["structuredContent"] as JsonObject;
        Check(sortData?["ok"]?.GetValue<bool>() == true
            && sortData?["dryRun"]?.GetValue<bool>() == true
            && sortData?["totalFiles"]?.GetValue<int>() == 1
            && File.Exists(sortImg),
            "sort_media dryRun=true 返回预览统计且不移动原文件");
    }

    private static async Task TestStdioLoopEndToEndAsync(string configDir)
    {
        var executor = new McpToolExecutor(configDir, getRemovableDrives: () => Array.Empty<RemovableCard>());
        var session = new McpServerSession(configDir, executor.ExecuteAsync, appVersion: "1.0.110");

        string script = string.Join("\n", new[]
        {
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2024-11-05\"}}",
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}",
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}",
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"get_ingest_status\",\"arguments\":{}}}"
        }) + "\n";

        using var reader = new StringReader(script);
        using var writer = new StringWriter();
        await session.RunAsync(reader, writer, CancellationToken.None);

        string[] lines = writer.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        Check(lines.Length == 3, $"stdio 循环严格输出 3 条 JSON-RPC 响应（通知不回包，无杂音），实际 {lines.Length}");
        foreach (string line in lines)
        {
            var doc = JsonNode.Parse(line) as JsonObject;
            Check(doc?["jsonrpc"]?.GetValue<string>() == "2.0", "每行 stdout 均为严格合法的 JSON-RPC 2.0 对象");
        }
    }

    private static void TestSkillGuideAndConfigGenerators()
    {
        const string sampleExe = @"C:\Apps\MediaTools\MediaTools.WinUI.exe";
        string jsonCfg = McpSkillGuide.BuildMcpJsonConfig(sampleExe);
        using (var doc = JsonDocument.Parse(jsonCfg))
        {
            var srv = doc.RootElement.GetProperty("mcpServers").GetProperty("mediatools");
            Check(srv.GetProperty("command").GetString() == sampleExe, "JSON 配置含程序实际路径");
            Check(srv.GetProperty("args")[0].GetString() == "--mcp", "JSON 配置含 --mcp 参数");
        }

        string cliCmd = McpSkillGuide.BuildCliRegisterCommand(sampleExe);
        Check(cliCmd.Contains(sampleExe, StringComparison.Ordinal) && cliCmd.Contains("--mcp", StringComparison.Ordinal),
            "CLI 注册命令含程序实际路径与 --mcp 参数");

        string aiPrompt = McpSkillGuide.BuildAiSetupPrompt(sampleExe);
        Check(aiPrompt.Contains(sampleExe, StringComparison.Ordinal) && aiPrompt.Contains("--mcp", StringComparison.Ordinal),
            "给 AI 的配置指令含程序实际路径与 --mcp 参数");

        string manual = McpSkillGuide.BuildSkillMarkdown(sampleExe, "1.0.110");
        Check(manual.Contains("v1.0.110", StringComparison.Ordinal)
            && manual.Contains("get_ingest_status", StringComparison.Ordinal)
            && manual.Contains("convert_format", StringComparison.Ordinal)
            && manual.Contains("sort_media", StringComparison.Ordinal)
            && manual.Contains("parse_media", StringComparison.Ordinal)
            && manual.Contains("apply_watermark", StringComparison.Ordinal)
            && manual.Contains("create_photo_layout", StringComparison.Ordinal)
            && manual.Contains("split_lut", StringComparison.Ordinal)
            && manual.Contains("convert_timeline", StringComparison.Ordinal)
            && manual.Contains("避坑", StringComparison.Ordinal)
            && manual.Contains("常见注意事项", StringComparison.Ordinal),
            "内置 SKILL.md 说明书完整覆盖 8 项工具、参数与避坑指南");

        Check(McpServerHost.IsMcpArgumentPresent(new[] { "--mcp" })
            && McpServerHost.IsMcpArgumentPresent(new[] { "--MCP" })
            && !McpServerHost.IsMcpArgumentPresent(new[] { "--other" }),
            "McpServerHost 准确识别 --mcp 命令行参数");
    }

    private static void TestQuickJumpNavResolver()
    {
        double[] tops = { 100, 520, 940, 1380, 1800, 2180, 2600 };
        Check(SettingsSectionNavSupport.ResolveActiveSectionIndex(0, 2400, tops) == 0, "顶部滚动高亮第 0 分区（外观与通用）");
        Check(SettingsSectionNavSupport.ResolveActiveSectionIndex(900, 2400, tops) == 2, "滚至应用更新区高亮应用更新");
        Check(SettingsSectionNavSupport.ResolveActiveSectionIndex(1320, 2400, tops) == 3, "滚至工作区路径高亮工作区路径");
        Check(SettingsSectionNavSupport.ResolveActiveSectionIndex(1760, 2400, tops) == 4, "滚至配置备份高亮配置备份");
        Check(SettingsSectionNavSupport.ResolveActiveSectionIndex(2140, 2400, tops) == 5, "滚至 AI 访问高亮 AI 访问");
        Check(SettingsSectionNavSupport.ResolveActiveSectionIndex(2390, 2400, tops) == 6, "滚至页底自动高亮关于分区");
    }

    private static void TestStaticContracts(string repoRoot)
    {
        string props = File.ReadAllText(Path.Combine(repoRoot, @"winui\Directory.Build.props"));
        Check(props.Contains("<VersionPrefix>1.0.110</VersionPrefix>", StringComparison.Ordinal), "版本号为 1.0.110");

        string csproj = File.ReadAllText(Path.Combine(repoRoot, @"winui\src\MediaTools.WinUI\MediaTools.WinUI.csproj"));
        Check(csproj.Contains("DISABLE_XAML_GENERATED_MAIN", StringComparison.Ordinal), "MediaTools.WinUI.csproj 启用自定义 Main 支持无界面 --mcp");

        string program = File.ReadAllText(Path.Combine(repoRoot, @"winui\src\MediaTools.WinUI\Program.cs"));
        Check(program.Contains("McpServerHost.IsMcpArgumentPresent", StringComparison.Ordinal)
            && program.Contains("McpServerHost.RunStdio", StringComparison.Ordinal),
            "Program.cs 拦截 --mcp 先于 WinUI 界面启动");

        string settingsXaml = File.ReadAllText(Path.Combine(repoRoot, @"winui\src\MediaTools.WinUI\Pages\SettingsPage.xaml"));
        Check(settingsXaml.Contains("x:Name=\"SettingsNavRail\"", StringComparison.Ordinal)
            && settingsXaml.Contains("x:Name=\"SettingsJumpUpdate\"", StringComparison.Ordinal)
            && settingsXaml.Contains("x:Name=\"SettingsJumpWorkspace\"", StringComparison.Ordinal)
            && settingsXaml.Contains("x:Name=\"SettingsJumpBackup\"", StringComparison.Ordinal)
            && settingsXaml.Contains("x:Name=\"SettingsJumpAiAccess\"", StringComparison.Ordinal)
            && settingsXaml.Contains("x:Name=\"SettingsJumpAbout\"", StringComparison.Ordinal),
            "SettingsPage.xaml 包含左侧快捷跳转导航全部核心分区");

        Check(settingsXaml.Contains("x:Name=\"AiAccessToggle\"", StringComparison.Ordinal)
            && settingsXaml.Contains("x:Name=\"AiAccessStatusText\"", StringComparison.Ordinal)
            && settingsXaml.Contains("x:Name=\"CopyAiSetupPromptButton\"", StringComparison.Ordinal)
            && settingsXaml.Contains("x:Name=\"CopyMcpConfigButton\"", StringComparison.Ordinal)
            && settingsXaml.Contains("x:Name=\"CopyMcpCommandButton\"", StringComparison.Ordinal)
            && settingsXaml.Contains("x:Name=\"CopySkillManualButton\"", StringComparison.Ordinal)
            && settingsXaml.Contains("x:Name=\"ExportSkillManualButton\"", StringComparison.Ordinal),
            "SettingsPage.xaml 包含 AI 访问开关、连接状态、配置指令/JSON/CLI 复制与说明书复制导出按钮");
    }

    // ─────────────────────────── Synthetic Media Fixtures ───────────────────────────

    private static void WriteMinimalPcmWav(string path)
    {
        const int sampleRate = 8000;
        const short channels = 1;
        const short bitsPerSample = 16;
        const int samples = 800; // 0.1s
        int dataSize = samples * channels * (bitsPerSample / 8);

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var bw = new BinaryWriter(fs, Encoding.ASCII);
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataSize);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * channels * (bitsPerSample / 8));
        bw.Write((short)(channels * (bitsPerSample / 8)));
        bw.Write(bitsPerSample);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataSize);
        for (int i = 0; i < samples; i++)
        {
            short v = (short)(Math.Sin(2 * Math.PI * 440 * i / sampleRate) * 12000);
            bw.Write(v);
        }
    }

    private static byte[] CreateFakeFlacPayload()
    {
        byte[] data = new byte[256];
        data[0] = (byte)'f';
        data[1] = (byte)'L';
        data[2] = (byte)'a';
        data[3] = (byte)'C';
        for (int i = 4; i < data.Length; i++) data[i] = (byte)((i * 31) & 0xFF);
        return data;
    }

    private static byte[] BuildSyntheticNcm(byte[] audioPayload)
    {
        byte[] coreKey = { 0x68, 0x7A, 0x48, 0x52, 0x41, 0x6D, 0x73, 0x6F, 0x35, 0x6B, 0x49, 0x6E, 0x62, 0x61, 0x78, 0x57 };
        byte[] rc4Key = Encoding.ASCII.GetBytes("mediatools-mcp-ncm-key");
        byte[] plainKeyBlock = Encoding.ASCII.GetBytes("neteasecloudmusic").Concat(rc4Key).ToArray();

        byte[] encKeyBlock;
        using (var aes = Aes.Create())
        {
            aes.Key = coreKey;
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.PKCS7;
            using var enc = aes.CreateEncryptor();
            encKeyBlock = enc.TransformFinalBlock(plainKeyBlock, 0, plainKeyBlock.Length);
        }
        for (int i = 0; i < encKeyBlock.Length; i++) encKeyBlock[i] ^= 0x64;

        byte[] box = new byte[256];
        for (int i = 0; i < 256; i++) box[i] = (byte)i;
        int c = 0;
        for (int i = 0; i < 256; i++)
        {
            c = (c + box[i] + rc4Key[i % rc4Key.Length]) & 0xFF;
            (box[i], box[c]) = (box[c], box[i]);
        }
        byte[] keyStream = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            int j = (i + 1) & 0xFF;
            keyStream[i] = box[(box[j] + box[(box[j] + j) & 0xFF]) & 0xFF];
        }
        byte[] encryptedAudio = new byte[audioPayload.Length];
        for (int i = 0; i < audioPayload.Length; i++)
            encryptedAudio[i] = (byte)(audioPayload[i] ^ keyStream[i & 0xFF]);

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("CTENFDAM"));
        bw.Write((short)0);
        bw.Write(encKeyBlock.Length);
        bw.Write(encKeyBlock);
        bw.Write(0); // meta length = 0
        bw.Write(0); // crc
        bw.Write(new byte[5]); // gap
        bw.Write(0); // image length = 0
        bw.Write(encryptedAudio);
        return ms.ToArray();
    }

    private static string? FindOnPath(string exeName)
    {
        string? envPath = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(envPath)) return null;
        foreach (string dir in envPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "winui", "Directory.Build.props")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("找不到仓库根目录。");
    }
}
