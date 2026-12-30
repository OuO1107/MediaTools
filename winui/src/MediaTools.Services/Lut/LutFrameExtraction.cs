#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace MediaTools.Services.Lut;

/// <summary>抽帧尝试：mode = preroll / input / output / tail，见 <see cref="LutFrameExtraction.BuildArguments"/>。</summary>
public sealed record LutFrameAttempt(string Mode, long SeekMilliseconds)
{
    public string Description
    {
        get
        {
            var payload = new JsonObject
            {
                ["mode"] = JsonValue.Create(Mode),
                ["seekMilliseconds"] = JsonValue.Create(SeekMilliseconds)
            };
            return LutCubeNative.Call("lutcube.frame.describe", payload)["description"]!.GetValue<string>();
        }
    }
}

public sealed record LutFramePlan(long RequestedMilliseconds, long SafeMilliseconds, long DurationMilliseconds, IReadOnlyList<LutFrameAttempt> Attempts);

/// <summary>
/// #5 根治：视频抽帧的「安全时间戳 + 多级容错」阶梯（策略与执行位于原生后端 lutcube.frame.*）。
/// 病根是把 -ss 放在 -i 之前做输入定位，且位置被夹到「时长 − 1 帧」（= 文件最后一帧），
/// 正好落进长视频（如 2h48m）尾部没有完整收尾的 GOP，于是 h264 报
/// <c>Invalid NAL unit size / missing picture in access unit</c> 整帧失败。
/// 这里：① 时间戳离片尾至少留 <see cref="TailMarginMilliseconds"/>；② 一次失败自动换 6 种定位方式重试；
/// ③ 全程 -err_detect ignore_err -fflags +discardcorrupt，坏包不再一票否决；④ 全失败给人话提示。
/// </summary>
public static class LutFrameExtraction
{
    public const long TailMarginMilliseconds = 500;
    public const int DefaultMaxWidth = 900;

    /// <summary>离片尾至少留安全余量，避免戳进损坏的尾包；时长未知（≤0）时只夹下界，绝不退化成第 0 帧。</summary>
    public static long ClampToSafe(long position, long duration)
    {
        var payload = new JsonObject
        {
            ["position"] = JsonValue.Create(position),
            ["duration"] = JsonValue.Create(duration)
        };
        return LutCubeNative.Call("lutcube.frame.clamp", payload)["value"]!.GetValue<long>();
    }

    /// <summary>六种定位方式的阶梯，去重后返回。duration&lt;=0（未知时长）时不做片尾夹紧。</summary>
    public static LutFramePlan Plan(long position, long duration)
    {
        var payload = new JsonObject
        {
            ["position"] = JsonValue.Create(position),
            ["duration"] = JsonValue.Create(duration)
        };
        JsonObject response = LutCubeNative.Call("lutcube.frame.plan", payload);
        var attempts = new List<LutFrameAttempt>();
        if (response["attempts"] is JsonArray array)
        {
            foreach (JsonNode? node in array)
            {
                if (node is not JsonObject item) continue;
                attempts.Add(new LutFrameAttempt(
                    item["mode"]?.GetValue<string>() ?? "input",
                    item["seekMilliseconds"]?.GetValue<long>() ?? 0));
            }
        }
        return new LutFramePlan(
            response["requestedMilliseconds"]!.GetValue<long>(),
            response["safeMilliseconds"]!.GetValue<long>(),
            response["durationMilliseconds"]!.GetValue<long>(),
            attempts);
    }

    /// <summary>按尝试项拼 FFmpeg 参数；-ss 在 -i 之后即「输出精确定位」，可绕过坏索引。</summary>
    public static string BuildArguments(LutFrameAttempt attempt, string videoPath, string outputPath, int maxWidth, string? filter)
    {
        var payload = new JsonObject
        {
            ["mode"] = JsonValue.Create(attempt.Mode),
            ["seekMilliseconds"] = JsonValue.Create(attempt.SeekMilliseconds),
            ["videoPath"] = JsonValue.Create(videoPath),
            ["outputPath"] = JsonValue.Create(outputPath),
            ["maxWidth"] = JsonValue.Create(maxWidth),
            ["filter"] = filter is null ? null : JsonValue.Create(filter)
        };
        return LutCubeNative.Call("lutcube.frame.arguments", payload)["arguments"]!.GetValue<string>();
    }

    /// <summary>
    /// 执行抽帧阶梯，任何一级产出合法 PNG 就返回 true；全部失败返回 false 并给出人话 <paramref name="error"/>。
    /// </summary>
    public static bool TryExtract(string ffmpegPath, string videoPath, long position, long duration,
        string outputPath, int maxWidth, out string error, Action<string>? log = null,
        Func<bool>? cancelled = null, TimeSpan? perAttemptTimeout = null, Action<LutFrameAttempt>? onAttempt = null,
        string? filter = null)
    {
        error = string.Empty;
        var payload = new JsonObject
        {
            ["ffmpegPath"] = JsonValue.Create(ffmpegPath),
            ["videoPath"] = JsonValue.Create(videoPath),
            ["outputPath"] = JsonValue.Create(outputPath),
            ["position"] = JsonValue.Create(position),
            ["duration"] = JsonValue.Create(duration),
            ["maxWidth"] = JsonValue.Create(maxWidth),
            ["filter"] = filter is null ? null : JsonValue.Create(filter),
            ["perAttemptTimeoutMs"] = perAttemptTimeout.HasValue ? JsonValue.Create(perAttemptTimeout.Value.TotalMilliseconds) : null
        };
        int statusCalls = 0;
        Func<int>? status = cancelled is null ? null : () =>
        {
            if (statusCalls++ == 0) return 0;
            return cancelled() ? 1 : 0;
        };
        JsonObject response = LutCubeNative.CallStatus("lutcube.frame.extract", payload, status, acceptPayloadOnFailure: true);
        if (response["logs"] is JsonArray logs)
        {
            foreach (JsonNode? node in logs)
            {
                string line = node?.GetValue<string>() ?? string.Empty;
                log?.Invoke(line);
            }
        }
        if (response["attempts"] is JsonArray attempts)
        {
            foreach (JsonNode? node in attempts)
            {
                if (node is not JsonObject item) continue;
                onAttempt?.Invoke(new LutFrameAttempt(
                    item["mode"]?.GetValue<string>() ?? "input",
                    item["seekMilliseconds"]?.GetValue<long>() ?? 0));
            }
        }
        error = response["error"]?.GetValue<string>() ?? string.Empty;
        return response["success"]?.GetValue<bool>() == true;
    }

    /// <summary>打开 PNG 校验签名与尺寸，挡住「ffmpeg 退出码 0 但写出半个文件」。</summary>
    public static bool IsValidPng(string path)
    {
        var payload = new JsonObject { ["path"] = string.IsNullOrWhiteSpace(path) ? null : JsonValue.Create(path) };
        return LutCubeNative.Call("lutcube.frame.isvalidpng", payload)["valid"]?.GetValue<bool>() == true;
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";
}
