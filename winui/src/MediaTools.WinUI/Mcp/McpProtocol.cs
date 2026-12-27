#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.Core.Logging;
using MediaTools.WinUI.Settings;

namespace MediaTools.WinUI.Mcp;

internal sealed record McpToolCallResult(bool Ok, JsonObject Payload);

internal sealed record McpConnectionState(
    bool IsConnected,
    int? ActivePid,
    string ClientName,
    DateTimeOffset? LastActivityUtc);

/// <summary>MCP stdio 协议状态追踪（轻量文件信标，让设置页实时显示「已开启 · 等待连接 / 已连接」）。</summary>
internal static class McpPresenceTracker
{
    public const string StateFileName = "mcp-state.json";

    public static string GetStatePath(string configDirectory)
        => Path.Combine(configDirectory, StateFileName);

    public static void WriteHeartbeat(string configDirectory, string? clientName)
    {
        try
        {
            Directory.CreateDirectory(configDirectory);
            var payload = new JsonObject
            {
                ["pid"] = Environment.ProcessId,
                ["clientName"] = string.IsNullOrWhiteSpace(clientName) ? "AI 客户端" : clientName.Trim(),
                ["startedAtUtc"] = DateTimeOffset.UtcNow.ToString("O"),
                ["lastActivityUtc"] = DateTimeOffset.UtcNow.ToString("O")
            };
            string path = GetStatePath(configDirectory);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, payload.ToJsonString(), new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        catch { /* 存在性信标不影响 MCP 核心主流程 */ }
    }

    public static void ClearIfOwned(string configDirectory)
    {
        try
        {
            string path = GetStatePath(configDirectory);
            if (!File.Exists(path)) return;
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            int pid = node?["pid"]?.GetValue<int>() ?? -1;
            if (pid == Environment.ProcessId) File.Delete(path);
        }
        catch { }
    }

    public static McpConnectionState ReadState(string configDirectory)
    {
        try
        {
            string path = GetStatePath(configDirectory);
            if (!File.Exists(path)) return new McpConnectionState(false, null, string.Empty, null);
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (node is null) return new McpConnectionState(false, null, string.Empty, null);
            int pid = node["pid"]?.GetValue<int>() ?? 0;
            string client = node["clientName"]?.GetValue<string>() ?? "AI 客户端";
            DateTimeOffset? last = DateTimeOffset.TryParse(node["lastActivityUtc"]?.GetValue<string>(), out var parsed)
                ? parsed : null;
            if (pid <= 0 || !IsProcessAlive(pid))
                return new McpConnectionState(false, null, string.Empty, last);
            return new McpConnectionState(true, pid, client, last);
        }
        catch
        {
            return new McpConnectionState(false, null, string.Empty, null);
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>MediaTools MCP 服务器（stdio JSON-RPC 2.0，严格不写 stdout 杂音，实时读取配置家开关与预设）。</summary>
internal sealed class McpServerSession
{
    private const string DefaultProtocolVersion = "2025-06-18";
    private static readonly string[] SupportedProtocols = { "2025-06-18", "2025-03-26", "2024-11-05" };

    private static readonly JsonSerializerOptions WireJson = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions TextPayloadJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _configDirectory;
    private readonly Func<string, JsonObject?, WinUiSettings, CancellationToken, Task<McpToolCallResult>> _toolHandler;
    private readonly string _appVersion;
    private string _clientName = "AI 客户端";

    public McpServerSession(
        string configDirectory,
        Func<string, JsonObject?, WinUiSettings, CancellationToken, Task<McpToolCallResult>> toolHandler,
        string? appVersion = null)
    {
        _configDirectory = Path.GetFullPath(configDirectory);
        _toolHandler = toolHandler;
        _appVersion = string.IsNullOrWhiteSpace(appVersion) ? McpSkillGuide.ResolveAppVersion() : appVersion;
    }

    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken cancellationToken = default)
    {
        McpPresenceTracker.WriteHeartbeat(_configDirectory, _clientName);
        AppLog.Info("MCP", $"MCP stdio 会话已启动：config={_configDirectory} version={_appVersion}");
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line = await input.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                JsonNode? response = await HandleMessageAsync(line, cancellationToken).ConfigureAwait(false);
                if (response is not null)
                {
                    await output.WriteLineAsync(response.ToJsonString(WireJson)).ConfigureAwait(false);
                    await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            McpPresenceTracker.ClearIfOwned(_configDirectory);
            AppLog.Info("MCP", "MCP stdio 会话已结束。");
            AppLog.Flush();
        }
    }

    public async Task<JsonNode?> HandleMessageAsync(string rawLine, CancellationToken cancellationToken = default)
    {
        JsonObject? request;
        try
        {
            request = JsonNode.Parse(rawLine) as JsonObject;
        }
        catch (JsonException ex)
        {
            return BuildErrorResponse(null, -32700, "JSON 解析失败：" + ex.Message);
        }

        if (request is null)
            return BuildErrorResponse(null, -32600, "无效的 JSON-RPC 请求对象。");

        JsonNode? id = request["id"]?.DeepClone();
        string? method = request["method"]?.GetValue<string>();
        JsonObject? @params = request["params"] as JsonObject;

        // JSON-RPC 通知没有 id，绝不回包
        bool isNotification = id is null;
        if (string.IsNullOrWhiteSpace(method))
            return isNotification ? null : BuildErrorResponse(id, -32600, "缺少 method 字段。");

        try
        {
            switch (method)
            {
                case "initialize":
                {
                    string requestedProto = @params?["protocolVersion"]?.GetValue<string>() ?? DefaultProtocolVersion;
                    string negotiated = SupportedProtocols.Contains(requestedProto, StringComparer.Ordinal)
                        ? requestedProto : DefaultProtocolVersion;
                    string? client = @params?["clientInfo"]?["name"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(client))
                    {
                        _clientName = client;
                        McpPresenceTracker.WriteHeartbeat(_configDirectory, _clientName);
                    }

                    var result = new JsonObject
                    {
                        ["protocolVersion"] = negotiated,
                        ["capabilities"] = new JsonObject
                        {
                            ["tools"] = new JsonObject { ["listChanged"] = false }
                        },
                        ["serverInfo"] = new JsonObject
                        {
                            ["name"] = "mediatools",
                            ["title"] = "MediaTools",
                            ["version"] = _appVersion
                        },
                        ["instructions"] = "MediaTools MCP 提供素材整理与撤销、格式转换（无损优先）、媒体解析、批量水印、照片拼版、分离 LUT、时间线转换与收卡台状态查询 9 项工具。共用本机配置家；素材整理必须先 dryRun=true 向用户报告规划，用户确认后才能 dryRun=false，AI 调用绝不删除原件。外部工具未下载时返回 missingTools 而不崩溃。"
                    };
                    return isNotification ? null : BuildResultResponse(id, result);
                }

                case "notifications/initialized":
                case "notifications/cancelled":
                    return null;

                case "ping":
                    McpPresenceTracker.WriteHeartbeat(_configDirectory, _clientName);
                    return isNotification ? null : BuildResultResponse(id, new JsonObject());

                case "tools/list":
                {
                    McpPresenceTracker.WriteHeartbeat(_configDirectory, _clientName);
                    var toolsArr = new JsonArray();
                    foreach (McpToolDefinition def in McpToolCatalog.All)
                    {
                        toolsArr.Add(new JsonObject
                        {
                            ["name"] = def.Name,
                            ["title"] = def.Title,
                            ["description"] = def.Description,
                            ["inputSchema"] = def.InputSchema.DeepClone(),
                            ["outputSchema"] = def.OutputSchema.DeepClone(),
                            ["annotations"] = new JsonObject
                            {
                                ["title"] = def.Title,
                                ["readOnlyHint"] = def.ReadOnlyHint,
                                ["destructiveHint"] = def.DestructiveHint,
                                ["idempotentHint"] = def.IdempotentHint,
                                ["openWorldHint"] = def.OpenWorldHint
                            }
                        });
                    }
                    return isNotification ? null : BuildResultResponse(id, new JsonObject { ["tools"] = toolsArr });
                }

                case "tools/call":
                {
                    McpPresenceTracker.WriteHeartbeat(_configDirectory, _clientName);
                    string toolName = @params?["name"]?.GetValue<string>() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(toolName))
                        return isNotification ? null : BuildErrorResponse(id, -32602, "tools/call 缺少工具名称 name。");

                    if (!McpToolCatalog.All.Any(t => string.Equals(t.Name, toolName, StringComparison.Ordinal)))
                        return isNotification ? null : BuildErrorResponse(id, -32602, $"未知工具：{toolName}");

                    WinUiSettings settings = LoadSettingsSafe(out string? loadError);
                    if (loadError is not null)
                    {
                        var failPayload = new JsonObject
                        {
                            ["ok"] = false,
                            ["errorCode"] = McpErrorCodes.SettingsUnreadable,
                            ["message"] = "读取 MediaTools 设置失败，已拒绝执行：" + loadError
                        };
                        return isNotification ? null : BuildResultResponse(id, WrapToolResult(new McpToolCallResult(false, failPayload)));
                    }

                    if (!settings.AiAccess.Enabled)
                    {
                        AppLog.Warn("MCP", $"已拒绝 AI 客户端调用 {toolName}：AI 访问开关已关闭。");
                        var denied = new JsonObject
                        {
                            ["ok"] = false,
                            ["errorCode"] = McpErrorCodes.AiAccessDisabled,
                            ["tool"] = toolName,
                            ["message"] = "AI 客户端访问当前已关闭。请在 MediaTools「设置 → AI 访问」中开启“允许 AI 客户端访问”后重试。"
                        };
                        return isNotification ? null : BuildResultResponse(id, WrapToolResult(new McpToolCallResult(false, denied)));
                    }

                    JsonNode? rawArguments = @params?["arguments"];
                    if (rawArguments is not null && rawArguments is not JsonObject)
                    {
                        var invalidArguments = new JsonObject
                        {
                            ["ok"] = false,
                            ["errorCode"] = McpErrorCodes.InvalidArgument,
                            ["parameter"] = "arguments",
                            ["message"] = "参数 arguments 类型错误：需要 JSON 对象。"
                        };
                        return isNotification ? null : BuildResultResponse(id, WrapToolResult(new McpToolCallResult(false, invalidArguments)));
                    }

                    JsonObject args = rawArguments as JsonObject ?? new JsonObject();
                    if (McpToolCatalog.ValidateArguments(toolName, args) is McpToolCallResult invalid)
                        return isNotification ? null : BuildResultResponse(id, WrapToolResult(invalid));

                    McpToolCallResult callResult = await _toolHandler(toolName, args, settings, cancellationToken).ConfigureAwait(false);
                    return isNotification ? null : BuildResultResponse(id, WrapToolResult(callResult));
                }

                default:
                    return isNotification ? null : BuildErrorResponse(id, -32601, $"不支持的 MCP 方法：{method}");
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("MCP", $"处理方法 {method} 异常：{ex.Message}", ex);
            return isNotification ? null : BuildErrorResponse(id, -32603, "服务器内部错误：" + ex.Message);
        }
    }

    private WinUiSettings LoadSettingsSafe(out string? error)
    {
        error = null;
        try
        {
            var store = new JsonSettingsStore(_configDirectory);
            WinUiSettings loaded = store.Load();
            loaded.Normalize();
            return loaded;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return new WinUiSettings();
        }
    }

    private static JsonObject WrapToolResult(McpToolCallResult result)
    {
        string text = result.Payload.ToJsonString(TextPayloadJson);
        return new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text
                }
            },
            ["structuredContent"] = result.Payload.DeepClone(),
            ["isError"] = !result.Ok
        };
    }

    private static JsonObject BuildResultResponse(JsonNode? id, JsonObject result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result
    };

    private static JsonObject BuildErrorResponse(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message
        }
    };
}
