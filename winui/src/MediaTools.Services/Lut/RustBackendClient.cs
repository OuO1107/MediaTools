#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace MediaTools.Services.Lut;

internal sealed record LutPreviewBackendItem(
    int Index,
    string InputPath,
    string OriginalPngPath,
    string PreviewPngPath);

internal sealed record LutPreviewBackendResult(
    int Index,
    int Width,
    int Height,
    long OriginalBytes,
    long PreviewBytes,
    double DecodeResizeMs,
    double OriginalEncodeMs,
    double LutApplyMs,
    double PreviewEncodeMs,
    double ElapsedMs);

internal sealed record LutPreviewBackendBatchResult(
    int WorkerThreads,
    IReadOnlyList<LutPreviewBackendResult> Items);

internal static class RustBackendClient
{
    private const uint ExpectedApiVersion = 1;
    private const string LibraryName = "rust_lut_backend";
    private const string PreviewBatchOperation = "lut.preview.batch";
    private static readonly JsonSerializerOptions ResponseOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CancellationStatusCallback(IntPtr context);

    private static readonly CancellationStatusCallback CancellationThunk = GetCancellationStatus;

    [DllImport(LibraryName, EntryPoint = "mt_backend_abi_version", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint GetApiVersion();

    [DllImport(LibraryName, EntryPoint = "mt_backend_execute_json", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ExecuteJson(
        [In] byte[] requestJson,
        nuint requestLength,
        IntPtr lutValues,
        nuint lutValueCount,
        CancellationStatusCallback cancellationCallback,
        IntPtr cancellationContext,
        out IntPtr responseJson,
        out nuint responseLength);

    [DllImport(LibraryName, EntryPoint = "mt_backend_free_buffer", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FreeBuffer(IntPtr buffer, nuint length);

    public static LutPreviewBackendBatchResult ProcessLutPreviewBatch(
        CubeLut lut,
        IReadOnlyList<LutPreviewBackendItem> items,
        Func<int> getCancellationStatus)
    {
        ArgumentNullException.ThrowIfNull(lut);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(getCancellationStatus);
        if (items.Count == 0) throw new ArgumentException("LUT 批量请求没有图片。", nameof(items));
        if (!Environment.Is64BitProcess) throw new PlatformNotSupportedException("Rust 后端只支持 x64 进程。");

        uint actualApiVersion = GetApiVersion();
        if (actualApiVersion != ExpectedApiVersion)
            throw new InvalidOperationException($"Rust 后端 API 版本不匹配：{actualApiVersion}。");

        float[] lutValues = Flatten(lut.Values);
        byte[] requestJson = JsonSerializer.SerializeToUtf8Bytes(new
        {
            apiVersion = ExpectedApiVersion,
            operation = PreviewBatchOperation,
            payload = new
            {
                cubeSize = lut.Size,
                domainMin = new[] { lut.DomainMin.X, lut.DomainMin.Y, lut.DomainMin.Z },
                domainMax = new[] { lut.DomainMax.X, lut.DomainMax.Y, lut.DomainMax.Z },
                maxLongEdge = 900,
                items = items.Select(item => new
                {
                    index = item.Index,
                    inputPath = item.InputPath,
                    originalPngPath = item.OriginalPngPath,
                    previewPngPath = item.PreviewPngPath
                }).ToArray()
            }
        });

        GCHandle lutHandle = GCHandle.Alloc(lutValues, GCHandleType.Pinned);
        GCHandle cancellationHandle = GCHandle.Alloc(getCancellationStatus);
        IntPtr responsePointer = IntPtr.Zero;
        nuint responseLength = 0;
        try
        {
            int status = ExecuteJson(
                requestJson,
                (nuint)requestJson.Length,
                lutHandle.AddrOfPinnedObject(),
                (nuint)lutValues.Length,
                CancellationThunk,
                GCHandle.ToIntPtr(cancellationHandle),
                out responsePointer,
                out responseLength);
            if (status != 0) throw new InvalidOperationException($"Rust 后端 ABI 调用失败，状态码 {status}。");
            if (responsePointer == IntPtr.Zero || responseLength == 0)
                throw new InvalidOperationException("Rust 后端返回了空响应。");
            if (responseLength > int.MaxValue) throw new InvalidOperationException("Rust 后端响应超过可读取长度。");

            byte[] responseBytes = new byte[(int)responseLength];
            Marshal.Copy(responsePointer, responseBytes, 0, responseBytes.Length);
            BackendResponse? response = JsonSerializer.Deserialize<BackendResponse>(responseBytes, ResponseOptions);
            if (response is null) throw new InvalidOperationException("Rust 后端响应 JSON 无效。");
            if (response.ApiVersion != ExpectedApiVersion)
                throw new InvalidOperationException($"Rust 后端响应 API 版本不匹配：{response.ApiVersion}。");
            if (!response.Success)
            {
                if (response.Cancelled) throw new OperationCanceledException(response.Error ?? "已取消 LUT 处理。");
                if (response.TimedOut) throw new TimeoutException(response.Error ?? "LUT 处理超时。");
                throw new InvalidOperationException(response.Error ?? "Rust 后端处理失败。");
            }
            if (response.Items is null || response.Items.Count != items.Count)
                throw new InvalidOperationException("Rust 后端返回的图片数量不符。");

            var results = new LutPreviewBackendResult[response.Items.Count];
            for (int index = 0; index < response.Items.Count; index++)
            {
                BackendItemResult item = response.Items[index];
                if (item.Index != items[index].Index)
                    throw new InvalidOperationException("Rust 后端返回的图片顺序不符。");
                results[index] = new LutPreviewBackendResult(
                    item.Index,
                    item.Width,
                    item.Height,
                    item.OriginalBytes,
                    item.PreviewBytes,
                    item.DecodeResizeMs,
                    item.OriginalEncodeMs,
                    item.LutApplyMs,
                    item.PreviewEncodeMs,
                    item.ElapsedMs);
            }
            return new LutPreviewBackendBatchResult(response.WorkerThreads, results);
        }
        finally
        {
            if (responsePointer != IntPtr.Zero) FreeBuffer(responsePointer, responseLength);
            cancellationHandle.Free();
            lutHandle.Free();
            GC.KeepAlive(CancellationThunk);
        }
    }

    private static float[] Flatten(Vector3[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var flattened = new float[checked(values.Length * 3)];
        for (int index = 0; index < values.Length; index++)
        {
            Vector3 value = values[index];
            flattened[index * 3] = value.X;
            flattened[index * 3 + 1] = value.Y;
            flattened[index * 3 + 2] = value.Z;
        }
        return flattened;
    }

    private static int GetCancellationStatus(IntPtr context)
    {
        if (context == IntPtr.Zero) return 0;
        try
        {
            var cancellationStatus = (Func<int>?)GCHandle.FromIntPtr(context).Target;
            return cancellationStatus?.Invoke() ?? 0;
        }
        catch
        {
            return 2;
        }
    }

    private sealed class BackendResponse
    {
        public uint ApiVersion { get; init; }
        public bool Success { get; init; }
        public bool Cancelled { get; init; }
        public bool TimedOut { get; init; }
        public int WorkerThreads { get; init; }
        public string? Error { get; init; }
        public List<BackendItemResult>? Items { get; init; }
    }

    private sealed class BackendItemResult
    {
        public int Index { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public long OriginalBytes { get; init; }
        public long PreviewBytes { get; init; }
        public double DecodeResizeMs { get; init; }
        public double OriginalEncodeMs { get; init; }
        public double LutApplyMs { get; init; }
        public double PreviewEncodeMs { get; init; }
        public double ElapsedMs { get; init; }
    }
}
