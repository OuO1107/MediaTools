#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.Native;

namespace MediaTools.Services.Lut;

/// <summary>
/// libmpv in-process software render host. All dynamic loading, option setup
/// (including "hwdec-codecs", "all", auto-copy hardware decoding and the
/// HasOpaquePixel first-frame transparent filter), event pumping and RGBA
/// rendering run inside the Rust player module; this type is the thin C#
/// seam over NativeBackendHost.Execute and CopyPlaybackFrame.
/// </summary>
public sealed class MpvSoftwarePlayer : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly ulong _sessionId;
    private readonly string _dllPath;
    private readonly string _filePath;
    private readonly int _width;
    private readonly int _height;
    private bool _paused;
    private bool _hasDeliveredFrame;
    private bool _disposed;

    public string FilePath => _filePath;
    public int Width => _width;
    public int Height => _height;
    public bool IsPaused { get { lock (_gate) return _paused; } }
    public bool HasDeliveredFrame { get { lock (_gate) return _hasDeliveredFrame; } }
    public bool IsDisposed { get { lock (_gate) return _disposed; } }

    private sealed class OpenRequest
    {
        public string DllPath { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public int Width { get; set; }
        public int Height { get; set; }
        public long PositionMs { get; set; }
    }

    private sealed class OpenResponse
    {
        public ulong SessionId { get; set; }
    }

    private sealed class RenderRequest
    {
        public ulong SessionId { get; set; }
        public bool RequireUpdate { get; set; }
    }

    private sealed class RenderResponse
    {
        public bool Ok { get; set; }
        public bool FrameReady { get; set; }
    }

    private sealed class PauseRequest
    {
        public ulong SessionId { get; set; }
        public bool Paused { get; set; }
    }

    private sealed class SeekRequest
    {
        public ulong SessionId { get; set; }
        public long PositionMs { get; set; }
        public bool Exact { get; set; }
    }

    private sealed class WaitRequest
    {
        public ulong SessionId { get; set; }
        public int TimeoutMs { get; set; }
    }

    private sealed class WaitResponse
    {
        public bool Signaled { get; set; }
    }

    private sealed class PropertyRequest
    {
        public ulong SessionId { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class PropertyResponse
    {
        public string? Value { get; set; }
    }

    private sealed class PositionRequest
    {
        public ulong SessionId { get; set; }
    }

    private sealed class PositionResponse
    {
        public long PositionMs { get; set; }
    }

    private sealed class CloseRequest
    {
        public ulong SessionId { get; set; }
    }

    private sealed class EmptyResponse
    {
    }

    private MpvSoftwarePlayer(ulong sessionId, string dllPath, string filePath, int width, int height)
    {
        _sessionId = sessionId;
        _dllPath = dllPath;
        _filePath = filePath;
        _width = width;
        _height = height;
    }

    public static MpvSoftwarePlayer Open(string dllPath, string path, int width, int height, long positionMs, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string fullDll = Path.GetFullPath(dllPath);
        string fullPath = Path.GetFullPath(path);
        var response = NativeBackendHost.Execute<OpenRequest, OpenResponse>(
            "player.mpv.open",
            new OpenRequest { DllPath = fullDll, Path = path, Width = width, Height = height, PositionMs = positionMs },
            null,
            () => token.IsCancellationRequested ? 1 : 0);
        if (response.Cancelled) throw new OperationCanceledException(token);
        if (!response.Success || response.Payload is null || response.Payload.SessionId == 0)
            throw new InvalidDataException(response.Error ?? "mpv_create 失败");
        return new MpvSoftwarePlayer(response.Payload.SessionId, fullDll, fullPath, width, height);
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

    private string? ReadProperty(string name)
    {
        try
        {
            var response = NativeBackendHost.Execute<PropertyRequest, PropertyResponse>(
                "player.mpv.property", new PropertyRequest { SessionId = _sessionId, Name = name });
            return response.Success ? response.Payload?.Value : null;
        }
        catch
        {
            return null;
        }
    }

    public string HwdecCurrent { get { lock (_gate) return _disposed ? "no" : ReadProperty("hwdec-current") ?? "no"; } }
    public string VideoOutput { get { lock (_gate) return _disposed ? "unknown" : ReadProperty("current-vo") ?? "unknown"; } }
    public bool VoConfigured { get { lock (_gate) return !_disposed && string.Equals(ReadProperty("vo-configured"), "yes", StringComparison.OrdinalIgnoreCase); } }
    public bool EofReached { get { lock (_gate) return !_disposed && string.Equals(ReadProperty("eof-reached"), "yes", StringComparison.OrdinalIgnoreCase); } }

    // 直接读取当前文件的两项累计值。缺失属性保留为 null，避免误报零掉帧。
    public (long? VideoOutput, long? Decoder) GetDropCounts()
    {
        lock (_gate)
        {
            if (_disposed) return (null, null);
            return (ReadCount("frame-drop-count"), ReadCount("decoder-frame-drop-count"));
        }

        long? ReadCount(string name) => long.TryParse(ReadProperty(name), out long count) && count >= 0 ? count : null;
    }

    public long PositionMs
    {
        get
        {
            lock (_gate)
            {
                if (_disposed) return 0;
                try
                {
                    var response = NativeBackendHost.Execute<PositionRequest, PositionResponse>(
                        "player.mpv.position", new PositionRequest { SessionId = _sessionId });
                    return response.Success && response.Payload is not null ? Math.Max(0, response.Payload.PositionMs) : 0;
                }
                catch
                {
                    return 0;
                }
            }
        }
    }

    public void Pause(bool value)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _paused = value;
            try
            {
                NativeBackendHost.Execute<PauseRequest, EmptyResponse>(
                    "player.mpv.pause", new PauseRequest { SessionId = _sessionId, Paused = value });
            }
            catch
            {
                // 与旧宿主一致：暂停属性写入失败不抛给 UI 线程。
            }
        }
    }

    public void Seek(long ms, bool exact = true)
    {
        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                NativeBackendHost.Execute<SeekRequest, EmptyResponse>(
                    "player.mpv.seek",
                    new SeekRequest { SessionId = _sessionId, PositionMs = Math.Max(0, ms), Exact = exact });
            }
            catch
            {
                // 与旧宿主一致：定位命令失败由后续属性状态体现。
            }
        }
    }

    /// <summary>等待 libmpv 通知有新帧可渲染或超时返回；彻底取消时抛出 <see cref="OperationCanceledException"/>。</summary>
    public bool WaitForUpdate(int timeoutMs, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var response = NativeBackendHost.Execute<WaitRequest, WaitResponse>(
            "player.mpv.wait",
            new WaitRequest { SessionId = _sessionId, TimeoutMs = Math.Max(1, timeoutMs) },
            null,
            () => token.IsCancellationRequested ? 1 : 0);
        if (response.Cancelled)
        {
            if (response.Payload?.Signaled == true) return true;
            token.ThrowIfCancellationRequested();
            return false;
        }
        return response.Success && response.Payload?.Signaled == true;
    }

    /// <summary>兼容旧入口：渲染当前帧。首帧未解出前仍返回 true，但推荐使用 <see cref="RenderIfReady"/> 跳过未就绪全零缓冲。</summary>
    public bool Render() => RenderIfReady(requireUpdate: false, out _);

    /// <summary>
    /// 按需渲染一帧到内部 RGBA 缓冲；Rust 宿主完成事件排空、MPV_RENDER_UPDATE_FRAME 判断、
    /// vo-configured 首帧探测以及 HasOpaquePixel 首帧透明过滤（防闪黑与全零帧进入 GPU LUT）。
    /// </summary>
    public bool RenderIfReady(bool requireUpdate, out bool frameReady)
    {
        frameReady = false;
        lock (_gate)
        {
            if (_disposed) return false;
            try
            {
                var response = NativeBackendHost.Execute<RenderRequest, RenderResponse>(
                    "player.mpv.render",
                    new RenderRequest { SessionId = _sessionId, RequireUpdate = requireUpdate });
                if (!response.Success || response.Payload is null) return false;
                frameReady = response.Payload.FrameReady;
                if (frameReady) _hasDeliveredFrame = true;
                return response.Payload.Ok;
            }
            catch
            {
                return false;
            }
        }
    }

    public byte[] CopyPixels() => CopyPixels(null);

    public byte[] CopyPixels(LutBufferPool? pool)
    {
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(MpvSoftwarePlayer));
            int length = checked(_width * _height * 4);
            byte[] pixels = pool?.Rent(length) ?? new byte[length];
            try
            {
                NativeBackendHost.CopyPlaybackFrame(_sessionId, pixels);
                return pixels;
            }
            catch
            {
                pool?.Return(pixels);
                throw;
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return ValueTask.CompletedTask;
            _disposed = true;
            try
            {
                NativeBackendHost.Execute<CloseRequest, EmptyResponse>(
                    "player.close", new CloseRequest { SessionId = _sessionId });
            }
            catch
            {
                // 关闭时在途回调已由 Rust 等待收束，C# 侧仍保证幂等。
            }
            return ValueTask.CompletedTask;
        }
    }
}
