#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.Core.Logging;
using MediaTools.Services.Native;
using MediaTools.WinUI.Settings;

namespace MediaTools.WinUI.Mcp;

internal sealed record McpToolCallResult(bool Ok, JsonObject Payload);

internal sealed record McpConnectionState(
    bool IsConnected,
    int? ActivePid,
    string ClientName,
    DateTimeOffset? LastActivityUtc);

internal static class AutomationNative
{
    public static JsonObject Call(string operation, JsonObject payload)
    {
        NativeResponse<JsonObject> response = NativeBackendHost.Execute<JsonObject, JsonObject>(operation, payload);
        if (!response.Success || response.Payload is null)
            throw new InvalidOperationException(response.Error ?? ("原生自动化操作失败：" + operation));
        return response.Payload;
    }
}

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
    private static readonly JsonSerializerOptions WireJson = new()
    {
        WriteIndented = false,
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
        bool notification = false;
        JsonNode? idNode = null;
        try
        {
            JsonObject prepared = AutomationNative.Call("automation.protocol.prepare", new JsonObject
            {
                ["line"] = rawLine,
                ["clientName"] = _clientName,
                ["appVersion"] = _appVersion,
                ["tools"] = McpToolCatalog.SerializeDefinitions()
            });
            string updatedClient = prepared["clientName"]?.GetValue<string>() ?? _clientName;
            _clientName = updatedClient;
            if (prepared["heartbeat"]?.GetValue<bool>() == true)
                McpPresenceTracker.WriteHeartbeat(_configDirectory, _clientName);
            if (prepared["response"] is JsonNode response)
                return response.DeepClone();

            if (prepared["call"] is not JsonObject call)
                return null;
            notification = call["notification"]?.GetValue<bool>() ?? true;
            idNode = call["id"]?.DeepClone();
            string toolName = call["toolName"]?.GetValue<string>() ?? string.Empty;

            WinUiSettings settings = LoadSettingsSafe(out string? loadError);
            McpToolCallResult callResult;
            if (loadError is not null)
            {
                callResult = new McpToolCallResult(false, HostErrorPayload("settings_unreadable", toolName, loadError));
            }
            else if (!settings.AiAccess.Enabled)
            {
                AppLog.Warn("MCP", $"已拒绝 AI 客户端调用 {toolName}：AI 访问开关已关闭。");
                callResult = new McpToolCallResult(false, HostErrorPayload("ai_access_disabled", toolName, string.Empty));
            }
            else
            {
                JsonObject validation = AutomationNative.Call("automation.protocol.validate_call", new JsonObject
                {
                    ["line"] = rawLine,
                    ["toolName"] = toolName,
                    ["tools"] = McpToolCatalog.SerializeDefinitions(),
                    ["errorCodes"] = McpToolExecutor.ErrorCodesJson()
                });
                if (validation["valid"]?.GetValue<bool>() != true)
                {
                    JsonObject invalidPayload = validation["payload"]?.DeepClone() as JsonObject ?? new JsonObject();
                    callResult = new McpToolCallResult(false, invalidPayload);
                }
                else
                {
                    JsonObject args = validation["arguments"]?.DeepClone() as JsonObject ?? new JsonObject();
                    try
                    {
                        callResult = await _toolHandler(toolName, args, settings, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warn("MCP", $"处理方法 tools/call 异常：{ex.Message}", ex);
                        return CompleteToolCall(idNode, notification, false, new JsonObject(), ex.Message);
                    }
                }
            }
            return CompleteToolCall(idNode, notification, callResult.Ok, callResult.Payload, null);
        }
        catch (Exception ex)
        {
            AppLog.Warn("MCP", $"处理 MCP 消息异常：{ex.Message}", ex);
            return CompleteToolCall(idNode, notification, false, new JsonObject(), ex.Message);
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

    private static JsonObject HostErrorPayload(string kind, string toolName, string detail)
    {
        JsonObject response = AutomationNative.Call("automation.protocol.host_error", new JsonObject
        {
            ["kind"] = kind,
            ["toolName"] = toolName,
            ["detail"] = detail,
            ["errorCodes"] = McpToolExecutor.ErrorCodesJson()
        });
        return response["payload"]?.DeepClone() as JsonObject ?? new JsonObject();
    }

    private static JsonNode? CompleteToolCall(JsonNode? id, bool notification, bool ok, JsonObject payload, string? errorMessage)
    {
        var request = new JsonObject
        {
            ["id"] = id?.DeepClone(),
            ["notification"] = notification,
            ["ok"] = ok,
            ["payload"] = payload.DeepClone()
        };
        if (errorMessage is not null) request["errorMessage"] = errorMessage;
        JsonObject response = AutomationNative.Call("automation.protocol.complete", request);
        return response["response"]?.DeepClone();
    }
}
