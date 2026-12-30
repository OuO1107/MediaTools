#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.Native;

namespace MediaTools.Services.Lut;

/// <summary>
/// LUT 视频预览专用音频宿主：FFmpeg 解码、PCM 对齐读取、winmm waveOut 输出与硬件主时钟
/// 全部由 Rust 播放器会话执行；本类保留原公共接口与日志回调，调度原生日志轮询与关闭。
/// 无音轨或无声卡时静默退化为纯视频时钟，绝不拖垮视频播放。
/// </summary>
public sealed class LutAudioPreview : IDisposable
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public const int BitsPerSample = 16;

    private const uint WAVE_MAPPER = unchecked((uint)-1);

    private readonly ulong _sessionId;
    private readonly long _startPositionMs;
    private readonly CancellationTokenSource _pollCts;
    private readonly Task _pollTask;
    private volatile bool _disposed;

    public bool IsActive
    {
        get
        {
            if (_disposed) return false;
            var state = QueryState();
            return state is not null && state.Active && !state.Failed;
        }
    }

    public long StartPositionMs => _startPositionMs;

    private sealed class StartRequest
    {
        public string Ffmpeg { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public long StartPositionMs { get; set; }
        public uint DeviceId { get; set; }
    }

    private sealed class StartResponse
    {
        public ulong SessionId { get; set; }
    }

    private sealed class SessionRequest
    {
        public ulong SessionId { get; set; }
    }

    private sealed class PollResponse
    {
        public string[]? Logs { get; set; }
        public bool Active { get; set; }
        public bool Failed { get; set; }
        public long QueuedBytes { get; set; }
        public long? PositionMs { get; set; }
    }

    private sealed class StateResponse
    {
        public bool Active { get; set; }
        public bool Failed { get; set; }
        public long QueuedBytes { get; set; }
        public long? PositionMs { get; set; }
    }

    private sealed class EmptyResponse
    {
    }

    private LutAudioPreview(ulong sessionId, long startPositionMs, Action<string>? log, CancellationToken token)
    {
        _sessionId = sessionId;
        _startPositionMs = startPositionMs;
        _pollCts = new CancellationTokenSource();
        var pollToken = _pollCts.Token;
        _pollTask = Task.Run(() => PollLoopAsync(sessionId, log, token, pollToken));
    }

    public static LutAudioPreview? TryStart(string ffmpeg, string path, long startPositionMs,
        CancellationToken token, Action<string>? log = null) =>
        TryStartOnDevice(ffmpeg, path, startPositionMs, token, WAVE_MAPPER, log);

    internal static LutAudioPreview? TryStartOnDevice(string ffmpeg, string path, long startPositionMs,
        CancellationToken token, uint deviceId, Action<string>? log = null)
    {
        if (!OperatingSystem.IsWindows()) return null;
        ulong sessionId = 0;
        try
        {
            long start = Math.Max(0, startPositionMs);
            var response = NativeBackendHost.Execute<StartRequest, StartResponse>(
                "player.audio.start",
                new StartRequest { Ffmpeg = ffmpeg, Path = path, StartPositionMs = start, DeviceId = deviceId });
            if (response.Cancelled) throw new OperationCanceledException(token);
            if (!response.Success || response.Payload is null || response.Payload.SessionId == 0)
                throw new IOException(response.Error ?? "无法启动音频解码 FFmpeg。");
            sessionId = response.Payload.SessionId;
            return new LutAudioPreview(sessionId, start, log, token);
        }
        catch (Exception error)
        {
            if (sessionId != 0)
            {
                try
                {
                    NativeBackendHost.Execute<SessionRequest, EmptyResponse>(
                        "player.close", new SessionRequest { SessionId = sessionId });
                }
                catch { }
            }
            log?.Invoke("LUT 音频预览启动失败，已回退静音时钟：" + error.Message);
            return null;
        }
    }

    private async Task PollLoopAsync(ulong sessionId, Action<string>? log, CancellationToken token, CancellationToken pollToken)
    {
        bool cancelSent = false;
        while (!pollToken.IsCancellationRequested)
        {
            if (token.IsCancellationRequested && !cancelSent)
            {
                cancelSent = true;
                try
                {
                    NativeBackendHost.Execute<SessionRequest, EmptyResponse>(
                        "player.audio.cancel", new SessionRequest { SessionId = sessionId });
                }
                catch { }
            }
            try
            {
                var response = NativeBackendHost.Execute<SessionRequest, PollResponse>(
                    "player.audio.poll", new SessionRequest { SessionId = sessionId });
                if (response.Cancelled) break;
                if (!response.Success) break;
                if (response.Payload?.Logs is { Length: > 0 } logs)
                {
                    foreach (string line in logs)
                    {
                        try { log?.Invoke(line); }
                        catch { }
                    }
                }
            }
            catch
            {
                break;
            }
            try { await Task.Delay(10, pollToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private StateResponse? QueryState()
    {
        if (_disposed) return null;
        try
        {
            var response = NativeBackendHost.Execute<SessionRequest, StateResponse>(
                "player.audio.state", new SessionRequest { SessionId = _sessionId });
            return response.Success ? response.Payload : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>返回当前真实音频播放位置（毫秒）；尚未出声或设备不可用时返回 null。</summary>
    public long? TryGetPositionMs()
    {
        if (_disposed) return null;
        var state = QueryState();
        if (state is null || state.Failed || !state.Active) return null;
        return state.PositionMs;
    }

    public long TotalQueuedBytes => _disposed ? 0 : QueryState()?.QueuedBytes ?? 0;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _pollCts.Cancel(); } catch { }
        try
        {
            NativeBackendHost.Execute<SessionRequest, EmptyResponse>(
                "player.audio.cancel", new SessionRequest { SessionId = _sessionId });
        }
        catch { }
        try
        {
            NativeBackendHost.Execute<SessionRequest, EmptyResponse>(
                "player.close", new SessionRequest { SessionId = _sessionId });
        }
        catch { }
        try { _pollTask.Wait(1500); } catch { }
        _pollCts.Dispose();
    }
}
