#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.Watermark;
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
        string requestedWorkDir = args.Length >= 2
            ? Path.GetFullPath(args[1])
            : Path.Combine(Path.GetTempPath(), "mt-mcp-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        string workDir = Directory.Exists(requestedWorkDir) && Directory.EnumerateFileSystemEntries(requestedWorkDir).Any()
            ? Path.Combine(requestedWorkDir, "run-" + Guid.NewGuid().ToString("N")[..8])
            : requestedWorkDir;
        Directory.CreateDirectory(workDir);
        Environment.SetEnvironmentVariable("MEDIATOOLS_TEST_ROOT", workDir);
        Environment.SetEnvironmentVariable("MEDIATOOLS_SORTER_STATE", Path.Combine(workDir, "sorter-state"));

        string? ffmpegPath = args.Length >= 3 && File.Exists(args[2]) ? Path.GetFullPath(args[2]) : FindOnPath("ffmpeg.exe");
        string? ffprobePath = args.Length >= 4 && File.Exists(args[3]) ? Path.GetFullPath(args[3]) : FindOnPath("ffprobe.exe");

        string configDir = Path.Combine(workDir, "config");
        Directory.CreateDirectory(configDir);

        await TestProtocolHandshakeAndToolListAsync(configDir);
        await TestAccessGateToggleAsync(configDir);
        await TestArgumentValidationAsync(workDir);
        await TestRealToolsCallsAsync(configDir, workDir, ffmpegPath, ffprobePath);
        await TestSortSafetyAndUndoAsync(workDir);
        await TestWatermarkPartialFailureAsync(workDir);
        await TestStdioLoopEndToEndAsync(configDir);
        TestSkillGuideAndConfigGenerators();
        TestQuickJumpNavResolver();
        TestStaticContracts(repoRoot);

        Console.WriteLine($"MCP_SELFTEST_OK ({_passed} assertions PASS)");
        return 0;
    }

    private static async Task<JsonObject> CallToolAsync(
        McpServerSession session, int id, string name, JsonNode? arguments = null)
    {
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = name,
                ["arguments"] = arguments ?? new JsonObject()
            }
        };
        JsonNode? response = await session.HandleMessageAsync(request.ToJsonString());
        return response?["result"] as JsonObject
            ?? throw new InvalidOperationException("tools/call 未返回 result 对象：" + response?.ToJsonString());
    }

    private static JsonObject Structured(JsonObject result)
        => result["structuredContent"] as JsonObject
            ?? throw new InvalidOperationException("tools/call 缺少 structuredContent：" + result.ToJsonString());

    private static void CheckInvalidArgument(JsonObject result, string parameter)
    {
        JsonObject data = Structured(result);
        Check(result["isError"]?.GetValue<bool>() == true
            && data["ok"]?.GetValue<bool>() == false
            && data["errorCode"]?.GetValue<string>() == McpErrorCodes.InvalidArgument
            && data["parameter"]?.GetValue<string>() == parameter
            && (data["message"]?.GetValue<string>() ?? string.Empty).Contains(parameter, StringComparison.Ordinal),
            $"参数错误返回 INVALID_ARGUMENT 并点名 {parameter}");
    }

    private static async Task TestProtocolHandshakeAndToolListAsync(string configDir)
    {
        var store = new JsonSettingsStore(configDir);
        store.Save(new WinUiSettings());

        var executor = new McpToolExecutor(configDir);
        var session = new McpServerSession(configDir, executor.ExecuteAsync, appVersion: "1.0.111");

        JsonNode? initResp = await session.HandleMessageAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"clientInfo\":{\"name\":\"TestClient\",\"version\":\"1.0\"}}}");
        Check(initResp is JsonObject, "initialize 返回有效 JSON-RPC 对象");
        Check(initResp!["result"]?["protocolVersion"]?.GetValue<string>() == "2025-06-18",
            "initialize 协商协议版本 2025-06-18");
        Check(initResp["result"]?["serverInfo"]?["name"]?.GetValue<string>() == "mediatools",
            "serverInfo.name 为 mediatools");

        JsonNode? legacyInit = await session.HandleMessageAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":101,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2024-11-05\"}}");
        Check(legacyInit?["result"]?["protocolVersion"]?.GetValue<string>() == "2024-11-05",
            "initialize 仍兼容 2024-11-05 协议版本");

        JsonNode? notifResp = await session.HandleMessageAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
        Check(notifResp is null, "JSON-RPC 通知不产生回包");

        JsonNode? pingResp = await session.HandleMessageAsync("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"ping\"}");
        Check(pingResp?["result"] is JsonObject, "ping 返回空结果对象");

        JsonNode? listResp = await session.HandleMessageAsync("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/list\"}");
        JsonArray? tools = listResp?["result"]?["tools"] as JsonArray;
        Check(tools is not null && tools.Count == 9, $"tools/list 枚举 9 个业务工具（实际 {tools?.Count}）");

        var names = tools!.Select(t => t?["name"]?.GetValue<string>() ?? "").ToHashSet(StringComparer.Ordinal);
        string[] expected =
        {
            "get_ingest_status", "convert_format", "sort_media", "undo_sort", "parse_media",
            "apply_watermark", "create_photo_layout", "split_lut", "convert_timeline"
        };
        foreach (string name in expected)
            Check(names.Contains(name), $"工具清单包含 {name}");
        Check(!names.Any(n => n.Contains("boss", StringComparison.OrdinalIgnoreCase)),
            "老板键等纯桌面交互未暴露为 MCP 工具");

        var toolObjects = tools!.OfType<JsonObject>().ToArray();
        Check(toolObjects.All(t => t["inputSchema"]?["type"]?.GetValue<string>() == "object"
            && t["inputSchema"]?["additionalProperties"]?.GetValue<bool>() == false
            && t["outputSchema"]?["type"]?.GetValue<string>() == "object"
            && t["outputSchema"]?["required"] is JsonArray
            && t["annotations"]?["readOnlyHint"] is JsonValue
            && t["annotations"]?["destructiveHint"] is JsonValue
            && t["annotations"]?["idempotentHint"] is JsonValue
            && t["annotations"]?["openWorldHint"] is JsonValue),
            "每个工具均具备 inputSchema、outputSchema 与只读/破坏性/开放世界标注");

        JsonObject sortTool = toolObjects.First(t => t["name"]?.GetValue<string>() == "sort_media");
        Check(sortTool["inputSchema"]?["properties"]?["groupMode"]?["minimum"]?.GetValue<int>() == 0
            && sortTool["inputSchema"]?["properties"]?["groupMode"]?["maximum"]?.GetValue<int>() == 2,
            "sort_media schema 写入 groupMode 范围 0..2");
        JsonObject watermarkTool = toolObjects.First(t => t["name"]?.GetValue<string>() == "apply_watermark");
        Check(watermarkTool["inputSchema"]?["properties"]?["opacity"]?["minimum"]?.GetValue<double>() == 0.05
            && watermarkTool["inputSchema"]?["properties"]?["opacity"]?["maximum"]?.GetValue<double>() == 1.0,
            "apply_watermark schema 写入 opacity 范围 0.05..1.0");
        JsonObject convertTool = toolObjects.First(t => t["name"]?.GetValue<string>() == "convert_format");
        HashSet<string> targetValues = (convertTool["inputSchema"]?["properties"]?["target"]?["enum"] as JsonArray)!
            .Select(item => item?.GetValue<string>() ?? string.Empty)
            .ToHashSet(StringComparer.Ordinal);
        Check(targetValues.Contains("restore") && targetValues.Contains("extract:ogg")
            && targetValues.Contains("webp-lossless") && !targetValues.Contains("avi"),
            "convert_format target 枚举覆盖实际支持格式且不含原始扩展名");
        JsonObject undoTool = toolObjects.First(t => t["name"]?.GetValue<string>() == "undo_sort");
        Check(undoTool["annotations"]?["destructiveHint"]?.GetValue<bool>() == true
            && undoTool["description"]?.GetValue<string>()?.Contains("复用界面", StringComparison.Ordinal) == true,
            "undo_sort 标注破坏性并说明复用界面一键撤销机制");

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
        var session = new McpServerSession(configDir, executor.ExecuteAsync, appVersion: "1.0.111");

        JsonObject denied = await CallToolAsync(session, 10, "get_ingest_status");
        JsonObject deniedData = Structured(denied);
        Check(denied["isError"]?.GetValue<bool>() == true
            && deniedData["errorCode"]?.GetValue<string>() == McpErrorCodes.AiAccessDisabled,
            "AI 访问开关关闭时返回 AI_ACCESS_DISABLED");

        JsonNode? unknown = await session.HandleMessageAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":11,\"method\":\"tools/call\",\"params\":{\"name\":\"non_existent_tool\",\"arguments\":{}}}");
        Check(unknown?["error"]?["code"]?.GetValue<int>() == -32602, "未知工具返回 JSON-RPC -32602");
    }

    private static async Task TestArgumentValidationAsync(string workDir)
    {
        string configDir = Path.Combine(workDir, "config-validation");
        Directory.CreateDirectory(configDir);
        var settings = new WinUiSettings();
        settings.AiAccess.Enabled = true;
        new JsonSettingsStore(configDir).Save(settings);
        var executor = new McpToolExecutor(configDir);
        var session = new McpServerSession(configDir, executor.ExecuteAsync, appVersion: "1.0.111");

        CheckInvalidArgument(
            await CallToolAsync(session, 30, "sort_media", new JsonObject { ["dryRun"] = true, ["typo"] = 1 }),
            "typo");
        CheckInvalidArgument(
            await CallToolAsync(session, 31, "sort_media", new JsonObject { ["dryRun"] = "yes" }),
            "dryRun");
        CheckInvalidArgument(
            await CallToolAsync(session, 32, "sort_media", new JsonObject { ["groupMode"] = 9 }),
            "groupMode");
        CheckInvalidArgument(
            await CallToolAsync(session, 33, "parse_media", new JsonObject()),
            "url");
        CheckInvalidArgument(
            await CallToolAsync(session, 34, "split_lut", new JsonObject { ["inputPath"] = "x.cube", ["precision"] = 7 }),
            "precision");
        CheckInvalidArgument(
            await CallToolAsync(session, 35, "convert_format", new JsonObject
            {
                ["inputs"] = new JsonArray { "x" },
                ["target"] = "avi"
            }),
            "target");
        CheckInvalidArgument(
            await CallToolAsync(session, 36, "apply_watermark", new JsonObject
            {
                ["inputs"] = new JsonArray { "x" },
                ["opacity"] = 1.5
            }),
            "opacity");
        CheckInvalidArgument(
            await CallToolAsync(session, 37, "get_ingest_status", JsonValue.Create("not-an-object")),
            "arguments");
        CheckInvalidArgument(
            await CallToolAsync(session, 38, "apply_watermark", new JsonObject
            {
                ["inputs"] = new JsonArray { 1, 2 }
            }),
            "inputs");
    }

    private static async Task TestRealToolsCallsAsync(
        string configDir, string workDir, string? ffmpegPath, string? ffprobePath)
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
        var session = new McpServerSession(configDir, executor.ExecuteAsync, appVersion: "1.0.111");

        JsonObject ingestResp = await CallToolAsync(session, 20, "get_ingest_status",
            new JsonObject { ["includeToolsStatus"] = true });
        Check(ingestResp["isError"]?.GetValue<bool>() == false, "get_ingest_status 调用成功");
        JsonObject ingestData = Structured(ingestResp);
        Check(ingestData["ok"]?.GetValue<bool>() == true
            && ingestData["cardCount"]?.GetValue<int>() == 1
            && ingestData["destinationRoot"]?.GetValue<string>() == ingestDest
            && ingestData["configDirectory"]?.GetValue<string>() == configDir
            && ingestData["missingTools"] is JsonArray,
            "get_ingest_status 返回完整结构化存储卡、目录与工具状态");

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

        JsonObject convResp = await CallToolAsync(session, 21, "convert_format", new JsonObject
        {
            ["inputs"] = convertInputs,
            ["outputDirectory"] = convertOut
        });
        Check(convResp["isError"]?.GetValue<bool>() == false, "convert_format 真调用成功");
        JsonObject convData = Structured(convResp);
        int expectedCount = !string.IsNullOrWhiteSpace(ffmpegPath) ? 2 : 1;
        Check(convData["ok"]?.GetValue<bool>() == true
            && convData["succeededCount"]?.GetValue<int>() == expectedCount
            && convData["failedCount"]?.GetValue<int>() == 0,
            $"convert_format 成功转换 {expectedCount} 项");
        JsonArray convResults = (convData["results"] as JsonArray)!;
        foreach (JsonNode? item in convResults)
        {
            string outPath = item?["outputPath"]?.GetValue<string>() ?? "";
            Check(File.Exists(outPath) && new FileInfo(outPath).Length > 0 && item?["isLossless"]?.GetValue<bool>() == true,
                $"转换产物真实落盘且无损标记正确：{Path.GetFileName(outPath)}");
        }
        Check((convData["outputDirectories"] as JsonArray)?.Count == 1, "convert_format 返回准确的输出目录清单");

        string noFfmpegConfig = Path.Combine(workDir, "config-no-ffmpeg");
        Directory.CreateDirectory(noFfmpegConfig);
        var noFfmpegSettings = new WinUiSettings();
        noFfmpegSettings.AiAccess.Enabled = true;
        new JsonSettingsStore(noFfmpegConfig).Save(noFfmpegSettings);
        var noFfmpegExecutor = new McpToolExecutor(noFfmpegConfig, resolveToolPath: (_, _) => null);
        var noFfmpegSession = new McpServerSession(noFfmpegConfig, noFfmpegExecutor.ExecuteAsync, appVersion: "1.0.111");

        string wavOnly = Path.Combine(convertIn, "missing-ff-test.wav");
        WriteMinimalPcmWav(wavOnly);
        JsonObject missingResp = await CallToolAsync(noFfmpegSession, 22, "convert_format", new JsonObject
        {
            ["inputs"] = new JsonArray { wavOnly },
            ["target"] = "flac"
        });
        JsonObject missingData = Structured(missingResp);
        JsonObject? missingFfmpeg = missingData["missingTools"]?[0] as JsonObject;
        Check(missingResp["isError"]?.GetValue<bool>() == true
            && missingData["errorCode"]?.GetValue<string>() == McpErrorCodes.MissingTools
            && missingFfmpeg is not null
            && missingFfmpeg["id"]?.GetValue<string>() == "ffmpeg"
            && missingFfmpeg.Count == 5
            && missingFfmpeg.ContainsKey("shortName")
            && missingFfmpeg.ContainsKey("displayName")
            && missingFfmpeg.ContainsKey("impact")
            && missingFfmpeg.ContainsKey("recordedPath"),
            "FFmpeg 缺失时返回结构化 MISSING_TOOLS 与完整 missingTools 形状");

        string lutDir = Path.Combine(workDir, "lut-work");
        Directory.CreateDirectory(lutDir);
        string cubePath = Path.Combine(lutDir, "identity.cube");
        File.WriteAllText(cubePath, "TITLE \"Identity\"\nLUT_3D_SIZE 2\n0 0 0\n1 0 0\n0 1 0\n1 1 0\n0 0 1\n1 0 1\n0 1 1\n1 1 1\n");
        JsonObject lutInspectResp = await CallToolAsync(session, 23, "split_lut", new JsonObject
        {
            ["inputPath"] = cubePath,
            ["action"] = "inspect"
        });
        JsonObject lutInspectData = Structured(lutInspectResp);
        Check(lutInspectData["ok"]?.GetValue<bool>() == true
            && lutInspectData["sourceSize"]?.GetValue<int>() == 2,
            "split_lut inspect 返回正确网格尺寸 2");

        string lutOutDir = Path.Combine(lutDir, "exported");
        JsonObject lutExportResp = await CallToolAsync(session, 24, "split_lut", new JsonObject
        {
            ["inputPath"] = cubePath,
            ["action"] = "export",
            ["mode"] = "color",
            ["outputPath"] = Path.Combine(lutOutDir, "out_color.cube"),
            ["precision"] = 6
        });
        JsonObject lutExportData = Structured(lutExportResp);
        Check(lutExportData["ok"]?.GetValue<bool>() == true
            && File.Exists(Path.Combine(lutOutDir, "out_color.cube")),
            "split_lut export 真导出 .cube 成功");
    }

    private static async Task TestSortSafetyAndUndoAsync(string workDir)
    {
        string sorterRoot = Path.Combine(workDir, "SorterInput");
        Directory.CreateDirectory(sorterRoot);
        string originalPath = Path.Combine(sorterRoot, "a.jpg");
        byte[] originalBytes = { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0xFF, 0xD9 };
        File.WriteAllBytes(originalPath, originalBytes);

        string configDir = Path.Combine(workDir, "config-sort");
        Directory.CreateDirectory(configDir);
        var store = new JsonSettingsStore(configDir);
        var settings = new WinUiSettings();
        settings.AiAccess.Enabled = true;
        settings.Sorter.LastRoot = sorterRoot;
        settings.Sorter.DeleteOriginalsAfterVerify = true;
        store.Save(settings);

        var executor = new McpToolExecutor(configDir, getRemovableDrives: () => Array.Empty<RemovableCard>());
        var session = new McpServerSession(configDir, executor.ExecuteAsync, appVersion: "1.0.111");

        JsonObject previewResp = await CallToolAsync(session, 40, "sort_media", new JsonObject
        {
            ["directory"] = sorterRoot,
            ["mode"] = "extension",
            ["dryRun"] = true,
            ["groupMode"] = 1
        });
        JsonObject preview = Structured(previewResp);
        Check(preview["ok"]?.GetValue<bool>() == true
            && preview["dryRun"]?.GetValue<bool>() == true
            && preview["requiresConfirmation"]?.GetValue<bool>() == true
            && preview["deleteOriginalsAfterVerify"]?.GetValue<bool>() == false
            && preview["totalFiles"]?.GetValue<int>() == 1
            && string.IsNullOrEmpty(preview["manifestPath"]?.GetValue<string>())
            && File.Exists(originalPath),
            "sort_media 默认仅预览、要求确认、强制不删原件且不移动文件");

        JsonObject runResp = await CallToolAsync(session, 41, "sort_media", new JsonObject
        {
            ["directory"] = sorterRoot,
            ["mode"] = "extension",
            ["dryRun"] = false,
            ["groupMode"] = 1
        });
        JsonObject runData = Structured(runResp);
        string targetPath = (runData["items"] as JsonArray)?[0]?["targetPath"]?.GetValue<string>() ?? string.Empty;
        string manifestPath = runData["manifestPath"]?.GetValue<string>() ?? string.Empty;
        WinUiSettings persistedAfterRun = store.Load();
        Check(runData["ok"]?.GetValue<bool>() == true
            && runData["deleteOriginalsAfterVerify"]?.GetValue<bool>() == false
            && !string.IsNullOrWhiteSpace(manifestPath)
            && targetPath.Length > 0 && File.Exists(targetPath)
            && File.ReadAllBytes(targetPath).SequenceEqual(originalBytes)
            && persistedAfterRun.Sorter.DeleteOriginalsAfterVerify
            && string.Equals(persistedAfterRun.Sorter.LastManifestPath, manifestPath, StringComparison.OrdinalIgnoreCase),
            "sort_media 即使界面开启核验后删除也不删原件，并持久化最近撤销记录");

        JsonObject undoResp = await CallToolAsync(session, 42, "undo_sort", new JsonObject());
        JsonObject undoData = Structured(undoResp);
        Check(undoResp["isError"]?.GetValue<bool>() == false
            && undoData["ok"]?.GetValue<bool>() == true
            && undoData["restoredCount"]?.GetValue<int>() == 1
            && undoData["skippedCount"]?.GetValue<int>() == 0
            && undoData["canUndoAgain"]?.GetValue<bool>() == false
            && File.Exists(originalPath)
            && File.ReadAllBytes(originalPath).SequenceEqual(originalBytes)
            && !File.Exists(targetPath)
            && string.IsNullOrEmpty(store.Load().Sorter.LastManifestPath),
            "undo_sort 默认复用上一批记录并完整恢复原件");

        JsonObject undoAgain = await CallToolAsync(session, 43, "undo_sort", new JsonObject());
        Check(Structured(undoAgain)["errorCode"]?.GetValue<string>() == McpErrorCodes.NoSortRecord,
            "没有上一批记录时 undo_sort 返回 NO_SORT_RECORD");

        string missingConfig = Path.Combine(workDir, "config-missing-model");
        Directory.CreateDirectory(missingConfig);
        var missingSettings = new WinUiSettings();
        missingSettings.AiAccess.Enabled = true;
        missingSettings.Sorter.LastRoot = sorterRoot;
        new JsonSettingsStore(missingConfig).Save(missingSettings);
        var missingExecutor = new McpToolExecutor(missingConfig, getRemovableDrives: () => Array.Empty<RemovableCard>());
        var missingSession = new McpServerSession(missingConfig, missingExecutor.ExecuteAsync, appVersion: "1.0.111");

        JsonObject blockedResp = await CallToolAsync(missingSession, 44, "sort_media", new JsonObject
        {
            ["directory"] = sorterRoot,
            ["mode"] = "orientation_accurate",
            ["dryRun"] = true
        });
        JsonObject blocked = Structured(blockedResp);
        JsonArray blockedMissing = (blocked["missingTools"] as JsonArray) ?? new JsonArray();
        var blockedIds = blockedMissing.Select(item => item?["id"]?.GetValue<string>() ?? string.Empty).ToHashSet(StringComparer.Ordinal);
        Check(blockedResp["isError"]?.GetValue<bool>() == true
            && blocked["errorCode"]?.GetValue<string>() == McpErrorCodes.MissingTools
            && blockedIds.Contains("orientation-model")
            && blockedIds.Contains("onnx-runtime")
            && blockedIds.Contains("ffmpeg")
            && blockedIds.Contains("ffprobe")
            && blockedMissing.All(item => item is JsonObject obj && obj.Count == 5 && obj.ContainsKey("recordedPath"))
            && !blocked.ContainsKey("totalFiles")
            && !blocked.ContainsKey("items")
            && File.Exists(originalPath),
            "准确模式缺模型/ONNX/FFmpeg/FFprobe 时提前返回 MISSING_TOOLS，不预览不降级");
    }

    private static async Task TestWatermarkPartialFailureAsync(string workDir)
    {
        string inputDir = Path.Combine(workDir, "watermark-in");
        string outputDir = Path.Combine(workDir, "watermark-out");
        Directory.CreateDirectory(inputDir);
        Directory.CreateDirectory(outputDir);
        string ok1 = Path.Combine(inputDir, "ok1.png");
        string ok2 = Path.Combine(inputDir, "ok2.png");
        string bad = Path.Combine(inputDir, "bad.png");
        WriteTestPng(ok1, 64, 32, (_, _) => ((byte)255, (byte)255, (byte)255, (byte)255));
        WriteTestPng(ok2, 64, 32, (_, _) => ((byte)200, (byte)210, (byte)220, (byte)255));
        File.WriteAllText(bad, "this is not a png");
        byte[] originalOk1 = File.ReadAllBytes(ok1);
        byte[] originalOk2 = File.ReadAllBytes(ok2);

        string configDir = Path.Combine(workDir, "config-watermark");
        Directory.CreateDirectory(configDir);
        var preset = new WatermarkPreset
        {
            Id = Guid.NewGuid(),
            Name = "测试水印",
            Opacity = 1,
            LandscapeSlot = new WatermarkSlot
            {
                CachedFileName = Guid.NewGuid().ToString("N") + ".png",
                OriginalFileName = "mark.png",
                Width = 8,
                Height = 8
            }
        };
        string markPath = WatermarkPresetStore.FilePath(preset, false);
        Directory.CreateDirectory(Path.GetDirectoryName(markPath)!);
        WriteTestPng(markPath, 8, 8, (x, y) => x == 0 && y == 0
            ? ((byte)255, (byte)0, (byte)0, (byte)255)
            : ((byte)0, (byte)0, (byte)0, (byte)0));

        var settings = new WinUiSettings();
        settings.AiAccess.Enabled = true;
        settings.Watermark.ActivePresetId = preset.Id;
        settings.Watermark.Presets.Add(preset);
        settings.Watermark.OutputFormat = OutputFormat.Png;
        new JsonSettingsStore(configDir).Save(settings);

        var executor = new McpToolExecutor(configDir, getRemovableDrives: () => Array.Empty<RemovableCard>());
        var session = new McpServerSession(configDir, executor.ExecuteAsync, appVersion: "1.0.111");
        JsonObject response = await CallToolAsync(session, 50, "apply_watermark", new JsonObject
        {
            ["inputs"] = new JsonArray { inputDir },
            ["presetName"] = "测试水印",
            ["outputFormat"] = "png",
            ["outputDirectory"] = outputDir
        });
        JsonObject data = Structured(response);
        JsonArray outputs = (data["outputs"] as JsonArray) ?? new JsonArray();
        JsonArray failed = (data["failed"] as JsonArray) ?? new JsonArray();
        JsonObject? failure = failed[0] as JsonObject;
        Check(response["isError"]?.GetValue<bool>() == true
            && data["ok"]?.GetValue<bool>() == false
            && data["totalCount"]?.GetValue<int>() == 3
            && data["succeededCount"]?.GetValue<int>() == 2
            && data["failedCount"]?.GetValue<int>() == 1
            && outputs.Count == 2
            && failed.Count == 1
            && failure?["sourcePath"]?.GetValue<string>() == bad
            && !string.IsNullOrWhiteSpace(failure?["error"]?.GetValue<string>()),
            "apply_watermark 部分成功 ok=false，逐张报告成功数、失败数和 failed 清单");
        foreach (JsonNode? item in outputs)
        {
            string outputPath = item?["outputPath"]?.GetValue<string>() ?? string.Empty;
            Check(File.Exists(outputPath), "水印成功项输出文件真实落盘：" + Path.GetFileName(outputPath));
        }
        Check(File.ReadAllBytes(ok1).SequenceEqual(originalOk1) && File.ReadAllBytes(ok2).SequenceEqual(originalOk2),
            "apply_watermark 不修改原图");
    }

    private static async Task TestStdioLoopEndToEndAsync(string configDir)
    {
        var executor = new McpToolExecutor(configDir, getRemovableDrives: () => Array.Empty<RemovableCard>());
        var session = new McpServerSession(configDir, executor.ExecuteAsync, appVersion: "1.0.111");

        string script = string.Join("\n", new[]
        {
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\"}}",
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

        string claudeCmd = McpSkillGuide.BuildClaudeCodeRegisterCommand(sampleExe);
        string codexCmd = McpSkillGuide.BuildCodexRegisterCommand(sampleExe);
        string bothCommands = McpSkillGuide.BuildCliRegisterCommands(sampleExe);
        Check(claudeCmd.StartsWith("claude mcp add mediatools -- ", StringComparison.Ordinal)
            && claudeCmd.Contains(sampleExe, StringComparison.Ordinal) && claudeCmd.EndsWith(" --mcp", StringComparison.Ordinal),
            "Claude Code 注册命令使用 claude mcp add 且含实际路径");
        Check(codexCmd.StartsWith("codex mcp add mediatools -- ", StringComparison.Ordinal)
            && codexCmd.Contains(sampleExe, StringComparison.Ordinal) && codexCmd.EndsWith(" --mcp", StringComparison.Ordinal),
            "Codex 注册命令使用 codex mcp add 且含实际路径");
        Check(bothCommands.Contains("Claude Code：\n" + claudeCmd, StringComparison.Ordinal)
            && bothCommands.Contains("Codex：\n" + codexCmd, StringComparison.Ordinal),
            "CLI 注册文案把 Claude Code 与 Codex 分开为两条命令");

        string aiPrompt = McpSkillGuide.BuildAiSetupPrompt(sampleExe);
        Check(aiPrompt.Contains(claudeCmd, StringComparison.Ordinal)
            && aiPrompt.Contains(codexCmd, StringComparison.Ordinal)
            && aiPrompt.Contains("Claude Code 使用这条命令", StringComparison.Ordinal)
            && aiPrompt.Contains("Codex 使用这条命令", StringComparison.Ordinal)
            && aiPrompt.Contains("安全提醒", StringComparison.Ordinal),
            "给 AI 的配置指令分别列出 claude mcp add 与 codex mcp add");

        string manual = McpSkillGuide.BuildSkillMarkdown(sampleExe, "1.0.111");
        string[] toolNames =
        {
            "get_ingest_status", "convert_format", "sort_media", "undo_sort", "parse_media",
            "apply_watermark", "create_photo_layout", "split_lut", "convert_timeline"
        };
        Check(manual.Contains("v1.0.111", StringComparison.Ordinal)
            && toolNames.All(name => manual.Contains($"\"name\": \"{name}\"", StringComparison.Ordinal)),
            "内置 SKILL.md 完整覆盖 9 项工具且每个工具都有完整调用 JSON 示例");
        Check(manual.Contains("典型流程", StringComparison.Ordinal)
            && manual.Contains("查状态 → 预览 → 确认 → 执行 → 报输出路径", StringComparison.Ordinal)
            && manual.Contains("必须先传 `dryRun: true`", StringComparison.Ordinal)
            && manual.Contains("用户明确确认", StringComparison.Ordinal)
            && manual.Contains("AI 调用绝不删除原件", StringComparison.Ordinal)
            && manual.Contains("undo_sort", StringComparison.Ordinal),
            "SKILL 写死 dryRun 预览确认流程、不删原件与 undo_sort 用法");
        Check(manual.Contains("{ id, shortName, displayName, impact, recordedPath }", StringComparison.Ordinal)
            && manual.Contains("安全提醒", StringComparison.Ordinal)
            && manual.Contains("分享提醒", StringComparison.Ordinal)
            && manual.Contains(claudeCmd, StringComparison.Ordinal)
            && manual.Contains(codexCmd, StringComparison.Ordinal),
            "SKILL 写清 missingTools 形状、安全提醒、分享提醒与双 CLI 命令");
        Check(!manual.Contains("INVALID_ARGS", StringComparison.Ordinal)
            && !manual.Contains("PRESET_NOT_READY", StringComparison.Ordinal)
            && !manual.Contains("EXECUTION_FAILED", StringComparison.Ordinal),
            "SKILL 已删除实现中不存在的旧错误码");

        IReadOnlyList<(string Code, string Meaning)> errors = McpErrorCodes.All;
        Check(errors.All(item => manual.Contains($"`{item.Code}`", StringComparison.Ordinal)),
            "SKILL 错误码清单包含实际实现中的全部错误码");

        Check(McpServerHost.IsMcpArgumentPresent(new[] { "--mcp" })
            && McpServerHost.IsMcpArgumentPresent(new[] { "--MCP" })
            && !McpServerHost.IsMcpArgumentPresent(new[] { "--other" }),
            "McpServerHost 准确识别 --mcp 命令行参数");
    }

    private static void TestQuickJumpNavResolver()
    {
        double[] tops = { 100, 520, 940, 1380, 1800, 2180, 2600 };
        Check(SettingsSectionNavSupport.OrderedKeys[0] == SettingsSectionNavSupport.KeyUpdate,
            "应用更新是设置页第一个快捷跳转分区");
        Check(SettingsSectionNavSupport.ResolveActiveSectionIndex(0, 2400, tops) == 0, "顶部滚动高亮应用更新");
        Check(SettingsSectionNavSupport.ResolveActiveSectionIndex(900, 2400, tops) == 2, "滚至外部工具区高亮外部工具");
        Check(SettingsSectionNavSupport.ResolveActiveSectionIndex(2390, 2400, tops) == 6, "滚至页底自动高亮关于分区");
    }

    private static void TestStaticContracts(string repoRoot)
    {
        string props = File.ReadAllText(Path.Combine(repoRoot, @"winui\Directory.Build.props"));
        Check(props.Contains("<VersionPrefix>1.0.113</VersionPrefix>", StringComparison.Ordinal), "版本号为 1.0.113");

        string csproj = File.ReadAllText(Path.Combine(repoRoot, @"winui\src\MediaTools.WinUI\MediaTools.WinUI.csproj"));
        Check(csproj.Contains("DISABLE_XAML_GENERATED_MAIN", StringComparison.Ordinal),
            "MediaTools.WinUI.csproj 启用自定义 Main 支持无界面 --mcp");

        string program = File.ReadAllText(Path.Combine(repoRoot, @"winui\src\MediaTools.WinUI\Program.cs"));
        Check(program.Contains("McpServerHost.IsMcpArgumentPresent", StringComparison.Ordinal)
            && program.Contains("McpServerHost.RunStdio", StringComparison.Ordinal),
            "Program.cs 拦截 --mcp 先于 WinUI 界面启动");

        string settingsXaml = File.ReadAllText(Path.Combine(repoRoot, @"winui\src\MediaTools.WinUI\Pages\SettingsPage.xaml"));
        Check(settingsXaml.Contains("x:Name=\"AiAccessToggle\"", StringComparison.Ordinal)
            && settingsXaml.Contains("开放 9 项本地媒体工具", StringComparison.Ordinal)
            && settingsXaml.Contains("本机任何程序或用户都能通过 stdio 调用", StringComparison.Ordinal)
            && settingsXaml.Contains("Claude / Codex 注册命令", StringComparison.Ordinal)
            && settingsXaml.Contains("分享前请先删除或替换", StringComparison.Ordinal),
            "设置页含安全提醒、9 项工具口径与 SKILL 分享提醒");

        string protocolSource = File.ReadAllText(Path.Combine(repoRoot, @"winui\src\MediaTools.WinUI\Mcp\McpProtocol.cs"));
        string executorSource = File.ReadAllText(Path.Combine(repoRoot, @"winui\src\MediaTools.WinUI\Mcp\McpToolExecutor.cs"));
        string combinedSource = protocolSource + "\n" + executorSource;
        Check(!Regex.IsMatch(combinedSource, "\\bError\\(\"")
            && !Regex.IsMatch(combinedSource, "\\[\"errorCode\"\\]\\s*=\\s*\""),
            "MCP 代码中的错误码全部走集中常量，无散落硬编码");

        HashSet<string> literalCodes = typeof(McpErrorCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!)
            .ToHashSet(StringComparer.Ordinal);
        HashSet<string> listedCodes = McpErrorCodes.All.Select(item => item.Code).ToHashSet(StringComparer.Ordinal);
        Check(literalCodes.SetEquals(listedCodes), "McpErrorCodes.All 与常量清单完全一致");
        FieldInfo[] codeFields = typeof(McpErrorCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string))
            .ToArray();
        Check(codeFields.All(field => combinedSource.Contains("McpErrorCodes." + field.Name, StringComparison.Ordinal)),
            "错误码清单中的每个常量都确实在 MCP 实现中使用");
    }

    // ─────────────────────────── Synthetic Media Fixtures ───────────────────────────

    private static void WriteMinimalPcmWav(string path)
    {
        const int sampleRate = 8000;
        const short channels = 1;
        const short bitsPerSample = 16;
        const int samples = 800;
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

    private static void WriteTestPng(
        string path, int width, int height, Func<int, int, (byte R, byte G, byte B, byte A)> pixel)
    {
        byte[] raw = new byte[height * (1 + width * 4)];
        int offset = 0;
        for (int y = 0; y < height; y++)
        {
            raw[offset++] = 0;
            for (int x = 0; x < width; x++)
            {
                (byte r, byte g, byte b, byte a) = pixel(x, y);
                raw[offset++] = r;
                raw[offset++] = g;
                raw[offset++] = b;
                raw[offset++] = a;
            }
        }

        byte[] compressed;
        using (var buffer = new MemoryStream())
        {
            using (var zlib = new ZLibStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
                zlib.Write(raw, 0, raw.Length);
            compressed = buffer.ToArray();
        }

        byte[] ihdr = new byte[13];
        WriteBigEndian(ihdr, 0, (uint)width);
        WriteBigEndian(ihdr, 4, (uint)height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        output.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        WritePngChunk(output, "IHDR", ihdr);
        WritePngChunk(output, "IDAT", compressed);
        WritePngChunk(output, "IEND", Array.Empty<byte>());
    }

    private static void WritePngChunk(Stream output, string type, byte[] data)
    {
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        byte[] length = new byte[4];
        WriteBigEndian(length, 0, (uint)data.Length);
        output.Write(length);
        output.Write(typeBytes);
        output.Write(data);
        uint crc = 0xFFFFFFFFu;
        foreach (byte value in typeBytes) crc = UpdateCrc(crc, value);
        foreach (byte value in data) crc = UpdateCrc(crc, value);
        byte[] checksum = new byte[4];
        WriteBigEndian(checksum, 0, ~crc);
        output.Write(checksum);
    }

    private static uint UpdateCrc(uint crc, byte value)
    {
        crc ^= value;
        for (int bit = 0; bit < 8; bit++)
            crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        return crc;
    }

    private static void WriteBigEndian(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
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
        bw.Write(0);
        bw.Write(0);
        bw.Write(new byte[5]);
        bw.Write(0);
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
