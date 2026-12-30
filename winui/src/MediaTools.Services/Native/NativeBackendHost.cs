#nullable enable

using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;

namespace MediaTools.Services.Native;

public sealed record NativeResponse<T>(
    uint ApiVersion,
    bool Success,
    bool Cancelled,
    bool TimedOut,
    string? Error,
    T? Payload) where T : class;

public sealed record NativeBatch<T>(int WorkerThreads, NativeItem<T>[] Items) where T : class;

public sealed record NativeItem<T>(
    int Index,
    bool Ok,
    bool Cancelled,
    bool TimedOut,
    string? Error,
    T? Data) where T : class;

public static class NativeBackendHost
{
    public const uint ApiVersion = 2;
    private const string LibraryName = "rust_lut_backend";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CancellationStatusCallback(IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ProgressCallback(IntPtr context, IntPtr json, nuint length);

    private static readonly CancellationStatusCallback CancellationThunk = GetCancellationStatus;
    private static readonly ProgressCallback ProgressThunk = OnProgress;

    [DllImport(LibraryName, EntryPoint = "mt_backend_abi_version", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint GetApiVersion();

    [DllImport(LibraryName, EntryPoint = "mt_backend_execute_json", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ExecuteJson(
        [In] byte[] requestJson,
        nuint requestLength,
        IntPtr binaryData,
        nuint binaryLength,
        CancellationStatusCallback? cancellationCallback,
        IntPtr cancellationContext,
        out IntPtr responseJson,
        out nuint responseLength);

    [DllImport(LibraryName, EntryPoint = "mt_backend_execute_progress", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ExecuteProgress(
        [In] byte[] requestJson, nuint requestLength, IntPtr binaryData, nuint binaryLength,
        CancellationStatusCallback? cancellationCallback, IntPtr context, ProgressCallback progress,
        out IntPtr responseJson, out nuint responseLength);

    [DllImport(LibraryName, EntryPoint = "mt_backend_free_buffer", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FreeBuffer(IntPtr buffer, nuint length);

    [DllImport(LibraryName, EntryPoint = "mt_backend_copy_frame", CallingConvention = CallingConvention.Cdecl)]
    private static extern int CopyFrame(ulong sessionId, [Out] byte[] destination, nuint byteLength);

    [DllImport(LibraryName, EntryPoint = "mt_backend_render_lut_rgba", CallingConvention = CallingConvention.Cdecl)]
    private static extern int RenderLutRgba([In, Out] byte[] pixels, nuint byteLength,
        [In] ref float values, nuint valuesByteLength, uint size, [In] float[] domain,
        float strength, uint flags, CancellationStatusCallback? callback, IntPtr context);

    internal static void RenderLut(byte[] pixels, Vector3[] values, int size, float[] domain,
        float strength, uint flags, CancellationToken token)
    {
        if (GetApiVersion() != ApiVersion) throw new InvalidOperationException("原生后端版本不匹配。");
        if (domain.Length != 6 || values.Length == 0) throw new ArgumentException("LUT 网格或定义域无效。");
        var channels = MemoryMarshal.Cast<Vector3, float>(values.AsSpan());
        CancellationStatusCallback? cancel = token.CanBeCanceled ? _ => token.IsCancellationRequested ? 1 : 0 : null;
        int status = RenderLutRgba(pixels, (nuint)pixels.Length, ref channels[0],
            (nuint)channels.Length * sizeof(float), (uint)size, domain, strength, flags, cancel, IntPtr.Zero);
        if (status == 1) throw new OperationCanceledException(token);
        if (status != 0) throw new InvalidOperationException($"CPU LUT 渲染失败，状态码 {status}。");
    }

    // 热路径复用播放池提供的精确尺寸数组。原生侧在返回前结束对该缓冲区的访问。
    internal static void CopyPlaybackFrame(ulong sessionId, byte[] destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (sessionId == 0 || destination.Length == 0) throw new ArgumentException("播放会话或帧缓冲区无效。");
        int status = CopyFrame(sessionId, destination, (nuint)destination.Length);
        if (status != 0) throw new InvalidOperationException($"读取播放帧失败，状态码 {status}。");
    }

    public static NativeResponse<TResponse> Execute<TRequest, TResponse>(
        string operation,
        TRequest payload,
        byte[]? binaryData = null,
        Func<int>? getCancellationStatus = null) where TResponse : class
        => ExecuteCore<TRequest, TResponse>(operation, payload, binaryData, (nuint)(binaryData?.Length ?? 0), getCancellationStatus);

    public static NativeResponse<TResponse> ExecuteWithProgress<TRequest, TResponse, TProgress>(
        string operation, TRequest payload, Action<TProgress> report, Func<int>? getCancellationStatus = null)
        where TResponse : class
    {
        ArgumentNullException.ThrowIfNull(report);
        return ExecuteCore<TRequest, TResponse>(operation, payload, null, 0, getCancellationStatus, bytes =>
        {
            var value = JsonSerializer.Deserialize<TProgress>(bytes, JsonOptions);
            if (value is null) throw new JsonException("原生后端返回了空进度。");
            report(value);
        });
    }

    // 同步调用期间固定原数组，避免逐帧分配并复制大块张量。
    internal static NativeResponse<TResponse> ExecuteFloat32<TRequest, TResponse>(
        string operation, TRequest payload, float[] values) where TResponse : class
        => ExecutePinned<TRequest, TResponse, float>(operation, payload, values);

    internal static NativeResponse<TResponse> ExecutePinned<TRequest, TResponse, TElement>(
        string operation, TRequest payload, TElement[] values) where TResponse : class where TElement : unmanaged
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("原生浮点输入需要小端平台。");
        nuint bytes = checked((nuint)values.Length * (nuint)Unsafe.SizeOf<TElement>());
        return ExecuteCore<TRequest, TResponse>(operation, payload, values, bytes, null);
    }

    private static NativeResponse<TResponse> ExecuteCore<TRequest, TResponse>(
        string operation, TRequest payload, Array? binaryData, nuint binaryLength,
        Func<int>? getCancellationStatus, Action<byte[]>? report = null) where TResponse : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentNullException.ThrowIfNull(payload);
        if (!Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("原生后端需要 x64 进程。");

        uint actualApiVersion = GetApiVersion();
        if (actualApiVersion != ApiVersion)
            throw new InvalidOperationException($"原生后端版本不匹配，需要 {ApiVersion}，当前 {actualApiVersion}。");

        byte[] requestJson = JsonSerializer.SerializeToUtf8Bytes(new
        {
            apiVersion = ApiVersion,
            operation,
            payload
        }, JsonOptions);
        GCHandle binaryHandle = default;
        GCHandle cancellationHandle = default;
        CancellationContext? callbackContext = null;
        IntPtr responsePointer = IntPtr.Zero;
        nuint responseLength = 0;
        try
        {
            if (binaryData is { Length: > 0 }) binaryHandle = GCHandle.Alloc(binaryData, GCHandleType.Pinned);
            if (getCancellationStatus is not null || report is not null)
            {
                callbackContext = new CancellationContext(getCancellationStatus, report);
                cancellationHandle = GCHandle.Alloc(callbackContext);
            }
            IntPtr binary = binaryHandle.IsAllocated ? binaryHandle.AddrOfPinnedObject() : IntPtr.Zero;
            IntPtr context = cancellationHandle.IsAllocated ? GCHandle.ToIntPtr(cancellationHandle) : IntPtr.Zero;
            var cancel = getCancellationStatus is null ? null : CancellationThunk;
            int status = report is null
                ? ExecuteJson(requestJson, (nuint)requestJson.Length, binary, binaryLength,
                    cancel, context, out responsePointer, out responseLength)
                : ExecuteProgress(requestJson, (nuint)requestJson.Length, binary, binaryLength,
                    cancel, context, ProgressThunk, out responsePointer, out responseLength);
            if (status != 0)
                throw new InvalidOperationException($"原生后端调用失败，状态码 {status}。");
            if (responsePointer == IntPtr.Zero || responseLength == 0 || responseLength > int.MaxValue)
                throw new InvalidOperationException("原生后端返回了无效缓冲区。");

            byte[] responseBytes = new byte[(int)responseLength];
            Marshal.Copy(responsePointer, responseBytes, 0, responseBytes.Length);
            NativeResponse<TResponse>? response = JsonSerializer.Deserialize<NativeResponse<TResponse>>(responseBytes, JsonOptions);
            if (response is null || response.ApiVersion != ApiVersion)
                throw new InvalidOperationException("原生后端响应信封无效。");
            if (callbackContext?.Error is Exception callbackError)
                throw new InvalidOperationException((report is null ? "取消回调发生内部异常：" : "原生后端回调发生内部异常：")
                    + callbackError.Message, callbackError);
            return response;
        }
        finally
        {
            if (responsePointer != IntPtr.Zero) FreeBuffer(responsePointer, responseLength);
            if (cancellationHandle.IsAllocated) cancellationHandle.Free();
            if (binaryHandle.IsAllocated) binaryHandle.Free();
            GC.KeepAlive(CancellationThunk);
        }
    }

    private static int OnProgress(IntPtr context, IntPtr json, nuint length)
    {
        if (context == IntPtr.Zero) return 3;
        var state = (CancellationContext?)GCHandle.FromIntPtr(context).Target;
        if (state?.Report is null) return 3;
        try
        {
            if (System.Threading.Volatile.Read(ref state.Error) is not null) return 3;
            if (json == IntPtr.Zero || length == 0 || length > int.MaxValue)
                throw new JsonException("原生进度缓冲区无效。");
            var bytes = new byte[(int)length];
            Marshal.Copy(json, bytes, 0, bytes.Length);
            state.Report(bytes);
            return state.Callback?.Invoke() ?? 0;
        }
        catch (Exception error)
        {
            System.Threading.Interlocked.CompareExchange(ref state.Error, error, null);
            return 3;
        }
    }

    private static int GetCancellationStatus(IntPtr context)
    {
        if (context == IntPtr.Zero) return 0;
        var state = (CancellationContext?)GCHandle.FromIntPtr(context).Target;
        if (state is null) return 3;
        try
        {
            if (System.Threading.Volatile.Read(ref state.Error) is not null) return 3;
            return state.Callback?.Invoke() ?? 0;
        }
        catch (Exception error)
        {
            System.Threading.Interlocked.CompareExchange(ref state.Error, error, null);
            return 3;
        }
    }

    private sealed class CancellationContext(Func<int>? callback, Action<byte[]>? report)
    {
        public Func<int>? Callback { get; } = callback;
        public Action<byte[]>? Report { get; } = report;
        public Exception? Error;
    }
}
