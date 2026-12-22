#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Services.Lut;

/// <summary>libmpv in-process software render host. mpv owns decode, audio and clock; no mpv.exe.</summary>
public sealed class MpvSoftwarePlayer : IAsyncDisposable
{
    private const ulong MpvRenderUpdateFrame = 1UL;
    private const int MpvEventNone = 0;
    private const int MpvEventEndFile = 7;

    private readonly object _gate = new();
    private readonly Api _api;
    private readonly IntPtr _handle;
    private readonly IntPtr _context;
    private readonly byte[] _buffer;
    private readonly GCHandle _bufferPin;
    private readonly IntPtr _sizeMem;
    private readonly IntPtr _strideMem;
    private readonly Utf8 _formatUtf8;
    private readonly IntPtr _renderParamsMem;
    private readonly AutoResetEvent _frameSignal = new(false);
    private readonly Api.UpdateCallbackFn _updateCallback;
    private readonly string _dllPath;
    private readonly string _filePath;
    private readonly int _width;
    private readonly int _height;
    private bool _hasDeliveredFrame;
    private bool _paused;
    private bool _disposed;

    public string FilePath => _filePath;
    public int Width => _width;
    public int Height => _height;
    public bool IsPaused { get { lock (_gate) return _paused; } }
    public bool HasDeliveredFrame { get { lock (_gate) return _hasDeliveredFrame; } }
    public bool IsDisposed { get { lock (_gate) return _disposed; } }

    private MpvSoftwarePlayer(Api api, IntPtr handle, IntPtr context, string dllPath, string filePath, int width, int height)
    {
        _api = api;
        _handle = handle;
        _context = context;
        _dllPath = Path.GetFullPath(dllPath);
        _filePath = Path.GetFullPath(filePath);
        _width = width;
        _height = height;
        _buffer = new byte[checked(width * height * 4)];
        _bufferPin = GCHandle.Alloc(_buffer, GCHandleType.Pinned);
        _sizeMem = Marshal.AllocHGlobal(sizeof(int) * 2);
        Marshal.WriteInt32(_sizeMem, width);
        Marshal.WriteInt32(_sizeMem + sizeof(int), height);
        _strideMem = Marshal.AllocHGlobal(sizeof(int));
        Marshal.WriteInt32(_strideMem, width * 4);
        _formatUtf8 = new Utf8("rgba");
        _renderParamsMem = Api.AllocateParams(new[]
        {
            new Param { Type = 17, Data = _sizeMem },
            new Param { Type = 18, Data = _formatUtf8.Pointer },
            new Param { Type = 19, Data = _strideMem },
            new Param { Type = 20, Data = _bufferPin.AddrOfPinnedObject() },
            new Param { Type = 0, Data = IntPtr.Zero }
        });
        // 回调实例必须由对象强引用保活，且回调内绝不调用任何 mpv API，仅置位信号唤醒渲染循环。
        _updateCallback = OnRenderUpdate;
        _api.SetUpdateCallback(_context, _updateCallback, IntPtr.Zero);
    }

    public static MpvSoftwarePlayer Open(string dllPath, string path, int width, int height, long positionMs, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var api = new Api(dllPath);
        IntPtr handle = api.Create();
        if (handle == IntPtr.Zero)
        {
            api.Dispose();
            throw new InvalidDataException("mpv_create 失败");
        }
        try
        {
            api.SetOption(handle, "vo", "libmpv");
            api.SetOption(handle, "gpu-api", "d3d11");
            api.SetOption(handle, "hwdec", "auto-copy");
            api.SetOption(handle, "hwdec-codecs", "all");
            api.SetOption(handle, "keep-open", "yes");
            // 关闭无关脚本与 OSD，缩短冷启动耗时并避免无意义状态叠加。
            api.TrySetOption(handle, "config", "no");
            api.TrySetOption(handle, "load-scripts", "no");
            api.TrySetOption(handle, "osc", "no");
            api.TrySetOption(handle, "osd-level", "0");
            api.TrySetOption(handle, "hr-seek", "yes");
            api.TrySetOption(handle, "audio-display", "no");
            string? logPath = Environment.GetEnvironmentVariable("MEDIATOOLS_MPV_LOG");
            if (!string.IsNullOrWhiteSpace(logPath))
                api.SetOption(handle, "log-file", Path.GetFullPath(logPath));
            if (positionMs > 0)
                api.SetOption(handle, "start", (positionMs / 1000d).ToString(CultureInfo.InvariantCulture));
            if (api.Initialize(handle) < 0)
                throw new InvalidDataException("mpv_initialize 失败");
            api.Command(handle, "loadfile", path, "replace");
            using var type = new Utf8("sw");
            IntPtr ctx = api.RenderCreate(handle, new[]
            {
                new Param { Type = 1, Data = type.Pointer },
                new Param { Type = 0, Data = IntPtr.Zero }
            });
            if (ctx == IntPtr.Zero)
                throw new InvalidDataException("mpv_render_context_create 失败");
            return new MpvSoftwarePlayer(api, handle, ctx, dllPath, path, width, height);
        }
        catch
        {
            api.Destroy(handle);
            api.Dispose();
            throw;
        }
    }

    public bool Matches(string dllPath, string path, int width, int height)
    {
        lock (_gate)
        {
            return !_disposed
                && _width == width
                && _height == height
                && string.Equals(_dllPath, Path.GetFullPath(dllPath), StringComparison.OrdinalIgnoreCase)
                && string.Equals(_filePath, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
        }
    }

    public string HwdecCurrent { get { lock (_gate) return _disposed ? "no" : _api.GetString(_handle, "hwdec-current") ?? "no"; } }
    public string VideoOutput { get { lock (_gate) return _disposed ? "unknown" : _api.GetString(_handle, "current-vo") ?? "unknown"; } }
    public bool VoConfigured { get { lock (_gate) return !_disposed && string.Equals(_api.GetString(_handle, "vo-configured"), "yes", StringComparison.OrdinalIgnoreCase); } }
    public bool EofReached { get { lock (_gate) return !_disposed && string.Equals(_api.GetString(_handle, "eof-reached"), "yes", StringComparison.OrdinalIgnoreCase); } }
    public long PositionMs
    {
        get
        {
            lock (_gate)
            {
                if (_disposed) return 0;
                return (long)Math.Max(0, (_api.GetDouble(_handle, "time-pos") ?? 0) * 1000);
            }
        }
    }

    public void Pause(bool value)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _paused = value;
            _api.SetProperty(_handle, "pause", value ? "yes" : "no");
            if (!value) _frameSignal.Set();
        }
    }

    public void Seek(long ms, bool exact = true)
    {
        lock (_gate)
        {
            if (_disposed) return;
            double seconds = Math.Max(0, ms) / 1000d;
            _api.Command(_handle, "seek", seconds.ToString(CultureInfo.InvariantCulture), exact ? "absolute+exact" : "absolute");
            _frameSignal.Set();
        }
    }

    /// <summary>等待 libmpv 通知有新帧可渲染或超时返回；严禁在无新帧时按 15.6ms 粗定时器空转。</summary>
    public bool WaitForUpdate(int timeoutMs, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int index = WaitHandle.WaitAny(new[] { _frameSignal, token.WaitHandle }, Math.Max(1, timeoutMs));
        if (index == 1) token.ThrowIfCancellationRequested();
        return index == 0;
    }

    /// <summary>兼容旧入口：渲染当前帧。首帧未解出前仍返回 true，但推荐使用 <see cref="RenderIfReady"/> 跳过未就绪全零缓冲。</summary>
    public bool Render() => RenderIfReady(requireUpdate: false, out _);

    /// <summary>
    /// 按需渲染一帧到内部 RGBA 缓冲：
    /// 1) 排空 mpv 事件队列；
    /// 2) 仅当 mpv 报告 <c>MPV_RENDER_UPDATE_FRAME</c>（或首次出帧前探测）才执行拷贝渲染；
    /// 3) 首帧尚未解出前 libmpv 软渲染会吐出整帧全 0（含 alpha=0），此处严格拦截不标记 <paramref name="frameReady"/>，
    ///    防止闪黑并避免将未初始化全零帧送入 GPU LUT 校验。正常视频帧（含纯黑场帧）经 swscale 转 RGBA 后 alpha=255。
    /// </summary>
    public bool RenderIfReady(bool requireUpdate, out bool frameReady)
    {
        frameReady = false;
        lock (_gate)
        {
            if (_disposed) return false;
            DrainEventsLocked();
            ulong flags = _api.RenderUpdate(_context);
            bool hasUpdate = (flags & MpvRenderUpdateFrame) != 0;
            if (requireUpdate && !hasUpdate)
            {
                if (_hasDeliveredFrame) return true;
                // 首帧尚未送出前，只有 vo 已配置好才尝试拉取首帧。
                if (!string.Equals(_api.GetString(_handle, "vo-configured"), "yes", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            int status = _api.Render(_context, _renderParamsMem);
            if (status < 0) return false;
            _api.ReportSwap(_context);
            if (!_hasDeliveredFrame)
            {
                if (!HasOpaquePixel(_buffer)) return true;
                _hasDeliveredFrame = true;
            }
            frameReady = true;
            return true;
        }
    }

    public byte[] CopyPixels() => CopyPixels(null);

    public byte[] CopyPixels(LutBufferPool? pool)
    {
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(MpvSoftwarePlayer));
            byte[] pixels = pool?.Rent(_buffer.Length) ?? new byte[_buffer.Length];
            try
            {
                Buffer.BlockCopy(_buffer, 0, pixels, 0, pixels.Length);
                return pixels;
            }
            catch
            {
                pool?.Return(pixels);
                throw;
            }
        }
    }

    private void OnRenderUpdate(IntPtr _)
    {
        try { _frameSignal.Set(); }
        catch (ObjectDisposedException) { }
    }

    private void DrainEventsLocked()
    {
        // 单次 Pump 可能只取到第一条日志/属性事件，循环消费直到队列清空。
        for (int i = 0; i < 64; i++)
        {
            IntPtr ev = _api.WaitEvent(_handle, 0);
            if (ev == IntPtr.Zero) break;
            int eventId = Marshal.ReadInt32(ev);
            if (eventId == MpvEventNone) break;
            if (eventId == MpvEventEndFile)
            {
                // 保持与 keep-open 一致，由外层通过 PositionMs / EofReached 判断自然播完。
            }
        }
    }

    private static bool HasOpaquePixel(byte[] rgba)
    {
        // 未解码前软渲染缓冲全 0（含 alpha=0）；真实视频帧（即使纯黑画面）转 RGBA 后 alpha=255。
        // 先快速抽查四角与中心，再扫描全帧，正常帧第 1 次检查即可命中。
        int length = rgba.Length;
        if (length < 4) return false;
        int center = ((length / 4) / 2) * 4;
        if (rgba[3] != 0 || rgba[center + 3] != 0 || rgba[length - 1] != 0) return true;
        for (int i = 3; i < length; i += 4)
            if (rgba[i] != 0) return true;
        return false;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return ValueTask.CompletedTask;
            _disposed = true;
            try { _api.SetUpdateCallback(_context, null, IntPtr.Zero); } catch { }
            try { _api.RenderFree(_context); } catch { }
            Marshal.FreeHGlobal(_renderParamsMem);
            _formatUtf8.Dispose();
            Marshal.FreeHGlobal(_strideMem);
            Marshal.FreeHGlobal(_sizeMem);
            if (_bufferPin.IsAllocated) _bufferPin.Free();
            try { _api.Destroy(_handle); } catch { }
            _api.Dispose();
            _frameSignal.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Utf8 : IDisposable
    {
        public readonly IntPtr Pointer;
        public Utf8(string s) => Pointer = Marshal.StringToCoTaskMemUTF8(s);
        public void Dispose() => Marshal.FreeCoTaskMem(Pointer);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Param
    {
        public int Type;
        public IntPtr Data;
    }

    private sealed class Api : IDisposable
    {
        private readonly IntPtr _dll;
        private readonly CreateFn _create;
        private readonly DestroyFn _destroy;
        private readonly SetOptFn _setOpt;
        private readonly InitFn _init;
        private readonly CmdFn _cmd;
        private readonly SetPropFn _setProp;
        private readonly GetStrFn _getStr;
        private readonly FreeFn _free;
        private readonly GetDoubleFn _getDouble;
        private readonly WaitFn _wait;
        private readonly RenderCreateFn _renderCreate;
        private readonly RenderUpdateFn _renderUpdate;
        private readonly RenderSetCallbackFn _renderSetCallback;
        private readonly RenderFn _render;
        private readonly RenderReportSwapFn? _renderReportSwap;
        private readonly RenderFreeFn _renderFree;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void UpdateCallbackFn(IntPtr ctx);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr CreateFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void DestroyFn(IntPtr h);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SetOptFn(IntPtr h, IntPtr n, IntPtr v);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int InitFn(IntPtr h);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CmdFn(IntPtr h, IntPtr[] args);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SetPropFn(IntPtr h, IntPtr n, IntPtr v);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr GetStrFn(IntPtr h, IntPtr n);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FreeFn(IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetDoubleFn(IntPtr h, IntPtr n, int format, out double value);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr WaitFn(IntPtr h, double timeout);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int RenderCreateFn(out IntPtr ctx, IntPtr h, IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate ulong RenderUpdateFn(IntPtr ctx);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void RenderSetCallbackFn(IntPtr ctx, UpdateCallbackFn? cb, IntPtr cbCtx);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int RenderFn(IntPtr ctx, IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void RenderReportSwapFn(IntPtr ctx);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void RenderFreeFn(IntPtr ctx);

        private static T F<T>(IntPtr d, string n) => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(d, n));
        private static T? TryF<T>(IntPtr d, string n) where T : class =>
            NativeLibrary.TryGetExport(d, n, out IntPtr addr) ? Marshal.GetDelegateForFunctionPointer<T>(addr) : null;

        public Api(string path)
        {
            _dll = NativeLibrary.Load(Path.GetFullPath(path));
            _create = F<CreateFn>(_dll, "mpv_create");
            _destroy = F<DestroyFn>(_dll, "mpv_destroy");
            _setOpt = F<SetOptFn>(_dll, "mpv_set_option_string");
            _init = F<InitFn>(_dll, "mpv_initialize");
            _cmd = F<CmdFn>(_dll, "mpv_command");
            _setProp = F<SetPropFn>(_dll, "mpv_set_property_string");
            _getStr = F<GetStrFn>(_dll, "mpv_get_property_string");
            _free = F<FreeFn>(_dll, "mpv_free");
            _getDouble = F<GetDoubleFn>(_dll, "mpv_get_property");
            _wait = F<WaitFn>(_dll, "mpv_wait_event");
            _renderCreate = F<RenderCreateFn>(_dll, "mpv_render_context_create");
            _renderUpdate = F<RenderUpdateFn>(_dll, "mpv_render_context_update");
            _renderSetCallback = F<RenderSetCallbackFn>(_dll, "mpv_render_context_set_update_callback");
            _render = F<RenderFn>(_dll, "mpv_render_context_render");
            _renderReportSwap = TryF<RenderReportSwapFn>(_dll, "mpv_render_context_report_swap");
            _renderFree = F<RenderFreeFn>(_dll, "mpv_render_context_free");
        }

        private static Utf8 S(string s) => new(s);
        public IntPtr Create() => _create();
        public void Destroy(IntPtr h) => _destroy(h);
        public int Initialize(IntPtr h) => _init(h);

        public void SetOption(IntPtr h, string n, string v)
        {
            using var a = S(n);
            using var b = S(v);
            int result = _setOpt(h, a.Pointer, b.Pointer);
            if (result < 0) throw new InvalidDataException($"mpv_set_option {n}={v} 失败，错误码 {result}");
        }

        public void TrySetOption(IntPtr h, string n, string v)
        {
            using var a = S(n);
            using var b = S(v);
            _setOpt(h, a.Pointer, b.Pointer);
        }

        public void SetProperty(IntPtr h, string n, string v)
        {
            using var a = S(n);
            using var b = S(v);
            _setProp(h, a.Pointer, b.Pointer);
        }

        public void Command(IntPtr h, params string[] values)
        {
            var a = new IntPtr[values.Length + 1];
            var u = new List<Utf8>(values.Length);
            try
            {
                for (int i = 0; i < values.Length; i++)
                {
                    u.Add(S(values[i]));
                    a[i] = u[i].Pointer;
                }
                _cmd(h, a);
            }
            finally
            {
                foreach (var x in u) x.Dispose();
            }
        }

        public string? GetString(IntPtr h, string n)
        {
            using var a = S(n);
            IntPtr p = _getStr(h, a.Pointer);
            if (p == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUTF8(p); }
            finally { _free(p); }
        }

        public double? GetDouble(IntPtr h, string n)
        {
            using var a = S(n);
            return _getDouble(h, a.Pointer, 5, out var v) < 0 ? null : v;
        }

        public IntPtr WaitEvent(IntPtr h, double timeout) => _wait(h, timeout);

        public IntPtr RenderCreate(IntPtr h, Param[] p)
        {
            IntPtr mem = AllocateParams(p);
            try { return _renderCreate(out var ctx, h, mem) < 0 ? IntPtr.Zero : ctx; }
            finally { Marshal.FreeHGlobal(mem); }
        }

        public ulong RenderUpdate(IntPtr ctx) => _renderUpdate(ctx);
        public void SetUpdateCallback(IntPtr ctx, UpdateCallbackFn? cb, IntPtr cbCtx) => _renderSetCallback(ctx, cb, cbCtx);
        public int Render(IntPtr ctx, IntPtr paramsMem) => _render(ctx, paramsMem);
        public void ReportSwap(IntPtr ctx) => _renderReportSwap?.Invoke(ctx);
        public void RenderFree(IntPtr ctx) => _renderFree(ctx);

        public static IntPtr AllocateParams(Param[] p)
        {
            int z = Marshal.SizeOf<Param>();
            IntPtr m = Marshal.AllocHGlobal(z * p.Length);
            for (int i = 0; i < p.Length; i++) Marshal.StructureToPtr(p[i], m + i * z, false);
            return m;
        }

        public void Dispose() => NativeLibrary.Free(_dll);
    }
}
