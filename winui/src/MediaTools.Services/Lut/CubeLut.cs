#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Threading;
using MediaTools.Services.Native;

namespace MediaTools.Services.Lut;

/// <summary>
/// 一张 3D LUT 的不可变数据（CUBE 文本解析结果）。
/// 解析、校验、定义域规则由原生后端 lutcube.cube.* 提供，C# 仅做数据组装与异常映射。
/// </summary>
public sealed record CubeLut(int Size, Vector3[] Values, string Title, Vector3 DomainMin, Vector3 DomainMax)
{
    /// <summary>标准 CUBE 文本解析：TITLE / DOMAIN_MIN / DOMAIN_MAX / LUT_3D_SIZE / 三列采样（红最快）。</summary>
    public static CubeLut Load(string path, CancellationToken token = default) => LoadChecked(path, token.ThrowIfCancellationRequested);

    /// <summary>双精度 CUBE 文本解析：供高精度重采样导出管线复用同一套语法校验，不把原始小数截断到 8-bit 或单精度。</summary>
    public static HighPrecisionCubeLut LoadHighPrecision(string path, CancellationToken token = default) =>
        LoadHighPrecisionChecked(path, token.ThrowIfCancellationRequested);

    /// <summary>仅扫描 CUBE 文件头快速读取 LUT_3D_SIZE（不读采样体），供 LUT 列表显示 17³/33³/65³ 尺寸标签。</summary>
    public static bool TryReadGridSize(string? path, out int size)
    {
        size = 0;
        try
        {
            var payload = new JsonObject { ["path"] = path is null ? null : JsonValue.Create(path) };
            JsonObject response = LutCubeNative.Call("lutcube.cube.tryreadgridsize", payload);
            bool ok = response["ok"]?.GetValue<bool>() == true;
            if (ok) size = response["size"]?.GetValue<int>() ?? 0;
            return ok;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    internal static CubeLut LoadChecked(string path, Action checkCancelled)
    {
        HighPrecisionCubeLut high = LoadHighPrecisionChecked(path, checkCancelled, requireFloatFinite: true);
        return high.ToCubeLut();
    }

    internal static HighPrecisionCubeLut LoadHighPrecisionChecked(string path, Action checkCancelled, bool requireFloatFinite = false)
    {
        var payload = new JsonObject
        {
            ["path"] = JsonValue.Create(path),
            ["requireFloatFinite"] = JsonValue.Create(requireFloatFinite)
        };
        JsonObject response = LutCubeNative.Call("lutcube.cube.load", payload, checkCancelled: checkCancelled);
        int size = response["size"]!.GetValue<int>();
        string title = response["title"]?.GetValue<string>() ?? string.Empty;
        RgbDouble min = LutCubeNative.ReadRgb(response["domainMin"]);
        RgbDouble max = LutCubeNative.ReadRgb(response["domainMax"]);
        double[] values = LutCubeNative.DecodeDoubles(response["valuesBase64"]!.GetValue<string>());
        var points = new RgbDouble[values.Length / 3];
        for (int i = 0; i < points.Length; i++)
            points[i] = new RgbDouble(values[i * 3], values[i * 3 + 1], values[i * 3 + 2]);
        return new HighPrecisionCubeLut(size, points, title, min, max);
    }

    internal static bool ValidDomain(Vector3 minimum, Vector3 maximum)
    {
        var payload = new JsonObject
        {
            ["min"] = LutCubeNative.DoubleArray(minimum.X, minimum.Y, minimum.Z),
            ["max"] = LutCubeNative.DoubleArray(maximum.X, maximum.Y, maximum.Z),
            ["requireFloatFinite"] = JsonValue.Create(false),
            ["vectorMode"] = JsonValue.Create(true)
        };
        return LutCubeNative.Call("lutcube.cube.validdomain", payload)["valid"]?.GetValue<bool>() == true;
    }

    internal static bool ValidDomain(RgbDouble minimum, RgbDouble maximum, bool requireFloatFinite = false)
    {
        var payload = new JsonObject
        {
            ["min"] = LutCubeNative.DoubleArray(minimum.R, minimum.G, minimum.B),
            ["max"] = LutCubeNative.DoubleArray(maximum.R, maximum.G, maximum.B),
            ["requireFloatFinite"] = JsonValue.Create(requireFloatFinite),
            ["vectorMode"] = JsonValue.Create(false)
        };
        return LutCubeNative.Call("lutcube.cube.validdomain", payload)["valid"]?.GetValue<bool>() == true;
    }

    /// <summary>
    /// 相对「恒等 LUT」的最大偏离（0~1）。依赖 GPU 预览引擎的采样语义，保留为 D3D 预览接口。
    /// </summary>
    public float MaxDeviationFromIdentity()
    {
        float worst = 0;
        foreach (float channel in new[] { 0f, .5f, 1f })
            foreach (float green in new[] { 0f, .5f, 1f })
                foreach (float red in new[] { 0f, 1f })
                {
                    var point = new Vector3(red, green, channel);
                    Vector3 mapped = GpuLutPreviewEngine.Sample(this, point);
                    worst = Math.Max(worst, Math.Abs(mapped.X - point.X));
                    worst = Math.Max(worst, Math.Abs(mapped.Y - point.Y));
                    worst = Math.Max(worst, Math.Abs(mapped.Z - point.Z));
                }
        return worst;
    }
}

internal static class LutCubeNative
{
    internal static JsonObject LutPayload(HighPrecisionCubeLut lut)
    {
        return new JsonObject
        {
            ["size"] = JsonValue.Create(lut.Size),
            ["domainMin"] = DoubleArray(lut.DomainMin.R, lut.DomainMin.G, lut.DomainMin.B),
            ["domainMax"] = DoubleArray(lut.DomainMax.R, lut.DomainMax.G, lut.DomainMax.B)
        };
    }

    internal static JsonArray DoubleArray(params double[] values)
    {
        var array = new JsonArray();
        foreach (double value in values) array.Add(JsonValue.Create(value));
        return array;
    }

    internal static byte[] EncodeFloats(Vector3[] values)
    {
        var bytes = new byte[values.Length * 3 * 4];
        int offset = 0;
        foreach (Vector3 value in values)
        {
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset, 4), value.X); offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset, 4), value.Y); offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset, 4), value.Z); offset += 4;
        }
        return bytes;
    }

    internal static RgbDouble ReadRgb(JsonNode? node)
    {
        JsonArray array = node!.AsArray();
        return new RgbDouble(array[0]!.GetValue<double>(), array[1]!.GetValue<double>(), array[2]!.GetValue<double>());
    }

    internal static double[] DecodeDoubles(string base64)
    {
        byte[] bytes = Convert.FromBase64String(base64);
        var values = new double[bytes.Length / 8];
        for (int i = 0; i < values.Length; i++)
            values[i] = BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(i * 8, 8));
        return values;
    }

    internal static float[] DecodeFloats(string base64)
    {
        byte[] bytes = Convert.FromBase64String(base64);
        var values = new float[bytes.Length / 4];
        for (int i = 0; i < values.Length; i++)
            values[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * 4, 4));
        return values;
    }

    internal static byte[]? EncodeNullable(params IEnumerable<RgbDouble>?[] values)
    {
        long points = 0;
        foreach (var array in values)
            if (array is not null)
                foreach (var _ in array) points++;
        if (points == 0) return null;
        var bytes = new byte[points * 3 * 8];
        int offset = 0;
        foreach (var array in values)
        {
            if (array is null) continue;
            foreach (RgbDouble value in array)
            {
                BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(offset, 8), value.R); offset += 8;
                BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(offset, 8), value.G); offset += 8;
                BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(offset, 8), value.B); offset += 8;
            }
        }
        return bytes;
    }

    internal static JsonObject Call(string operation, JsonObject payload, byte[]? binary = null,
        Action? checkCancelled = null, bool acceptPayloadOnFailure = false)
    {
        Exception? callbackError = null;
        Func<int>? status = null;
        if (checkCancelled is not null)
        {
            status = () =>
            {
                try { checkCancelled(); return 0; }
                catch (OperationCanceledException error) { callbackError = error; return 1; }
                catch (TimeoutException error) { callbackError = error; return 2; }
            };
        }
        return Execute(operation, payload, binary, status, acceptPayloadOnFailure, () => callbackError);
    }

    internal static JsonObject CallStatus(string operation, JsonObject payload, Func<int>? status,
        byte[]? binary = null, bool acceptPayloadOnFailure = false)
    {
        return Execute(operation, payload, binary, status, acceptPayloadOnFailure, null);
    }

    private static JsonObject Execute(string operation, JsonObject payload, byte[]? binary, Func<int>? status,
        bool acceptPayloadOnFailure, Func<Exception?>? callbackErrorAccessor)
    {
        NativeResponse<JsonObject> response = NativeBackendHost.Execute<JsonObject, JsonObject>(operation, payload, binary, status);
        if (acceptPayloadOnFailure && response.Payload is not null) return response.Payload;
        Exception? callbackError = callbackErrorAccessor?.Invoke();
        if (callbackError is not null && (response.Cancelled || response.TimedOut || !response.Success))
            throw callbackError;
        if (response.Success)
            return response.Payload ?? new JsonObject();
        if (response.Cancelled)
            throw new OperationCanceledException(response.Error ?? "操作已取消。");
        if (response.TimedOut)
            throw new TimeoutException(response.Error ?? "操作超时。");
        throw Map(response.Error ?? "原生后端调用失败。");
    }

    internal static Exception Map(string error)
    {
        string[] parts = error.Split('|', 3);
        string code = parts.Length > 0 ? parts[0] : string.Empty;
        string param = parts.Length > 1 ? parts[1] : string.Empty;
        string message = parts.Length > 2 ? parts[2] : error;
        return code switch
        {
            "A" => param.Length > 0 ? new ArgumentException(message, param) : new ArgumentException(message),
            "AN" => new ArgumentNullException(param),
            "AO" => param.Length > 0
                ? (message.Length > 0 ? new ArgumentOutOfRangeException(param, message) : new ArgumentOutOfRangeException(param))
                : new ArgumentOutOfRangeException(param),
            "ID" => new InvalidDataException(message),
            "NS" => new InvalidOperationException(message),
            "IO" => new IOException(message),
            "U" => new UnauthorizedAccessException(message),
            "NF" => new FileNotFoundException(message),
            "T" => new TimeoutException(message),
            "OC" => new OperationCanceledException(message),
            "F" => new FormatException(message),
            _ => new IOException(message)
        };
    }
}
