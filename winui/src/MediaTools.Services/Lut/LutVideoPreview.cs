#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.Native;

namespace MediaTools.Services.Lut;

public sealed record LutVideoFrame(byte[] Rgba, int Width, int Height, long PositionMs);
public sealed record LutVideoInfo(long DurationMs, double Fps, bool HasAudio = false, int Width = 0, int Height = 0);

/// <summary>帧池所有权计数：Produced 守恒于 Yielded + 各丢弃/归还路径，供诊断与压力测试核对。</summary>
public sealed class LutPreviewPipelineStats
{
    private long _produced, _yielded, _droppedByChannel, _droppedByAudioCatchUp;
    private long _returnedOnWriteFailure, _returnedOnDecodeAbort, _returnedOnCancelAfterRead, _returnedOnDrain;

    public long Produced => Interlocked.Read(ref _produced);
    public long Yielded => Interlocked.Read(ref _yielded);
    public long DroppedByChannel => Interlocked.Read(ref _droppedByChannel);
    public long DroppedByAudioCatchUp => Interlocked.Read(ref _droppedByAudioCatchUp);
    public long ReturnedOnWriteFailure => Interlocked.Read(ref _returnedOnWriteFailure);
    public long ReturnedOnDecodeAbort => Interlocked.Read(ref _returnedOnDecodeAbort);
    public long ReturnedOnCancelAfterRead => Interlocked.Read(ref _returnedOnCancelAfterRead);
    public long ReturnedOnDrain => Interlocked.Read(ref _returnedOnDrain);
    public long DroppedTotal => DroppedByChannel + DroppedByAudioCatchUp;
    public long ReturnedByPipeline => ReturnedOnWriteFailure + ReturnedOnDecodeAbort + ReturnedOnCancelAfterRead + ReturnedOnDrain;
    public long Accounted => Yielded + DroppedTotal + ReturnedByPipeline;

    internal void RecordProduced() => Interlocked.Increment(ref _produced);
    internal void RecordYielded() => Interlocked.Increment(ref _yielded);
    internal void RecordDroppedByChannel() => Interlocked.Increment(ref _droppedByChannel);
    internal void RecordDroppedByAudioCatchUp() => Interlocked.Increment(ref _droppedByAudioCatchUp);
    internal void RecordReturnedOnWriteFailure() => Interlocked.Increment(ref _returnedOnWriteFailure);
    internal void RecordReturnedOnDecodeAbort() => Interlocked.Increment(ref _returnedOnDecodeAbort);
    internal void RecordReturnedOnCancelAfterRead() => Interlocked.Increment(ref _returnedOnCancelAfterRead);
    internal void RecordReturnedOnDrain() => Interlocked.Increment(ref _returnedOnDrain);
}

/// <summary>
/// 一次播放只启动一个由 Rust 播放器宿主托管的 FFmpeg 解码会话；探帧、解码、PAM 解析、
/// 1MiB 分段管道读取、高精度节拍、音画追赶丢帧与容量 1 的 DropOldest 帧槽都在原生侧执行。
/// 本类保留原公共接口、帧池租还与 UI 帧所有权计数。
/// </summary>
public static class LutVideoPreview
{
    private const int DefaultPreviewWidth = 900;
    private const int DefaultPreviewHeight = 900;
    private const double DefaultPreviewFps = 24;

    private sealed class ProbeRequest
    {
        public string Ffmpeg { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
    }

    private sealed class ProbeResponse
    {
        public long DurationMs { get; set; }
        public double Fps { get; set; }
        public bool HasAudio { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }

    private sealed class OpenRequest
    {
        public string Ffmpeg { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public long PositionMs { get; set; }
        public int PreviewWidth { get; set; }
        public int PreviewHeight { get; set; }
        public double PreviewFps { get; set; }
        public long? InitialAudioClockMs { get; set; }
    }

    private sealed class OpenResponse
    {
        public ulong SessionId { get; set; }
    }

    private sealed class AudioClockRequest
    {
        public ulong SessionId { get; set; }
        public long? PositionMs { get; set; }
    }

    private sealed class NextRequest
    {
        public ulong SessionId { get; set; }
    }

    private sealed class VideoCounters
    {
        public long Produced { get; set; }
        public long DroppedChannel { get; set; }
        public long DroppedAudio { get; set; }
        public long ReturnedWriteFailure { get; set; }
        public long ReturnedDecodeAbort { get; set; }
        public long ReturnedDrain { get; set; }
    }

    private sealed class NextResponse
    {
        public string Status { get; set; } = string.Empty;
        public string? Error { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public long PositionMs { get; set; }
        public int FrameBytes { get; set; }
        public int LastWidth { get; set; }
        public int LastHeight { get; set; }
        public VideoCounters? Counters { get; set; }
    }

    private sealed class CloseRequest
    {
        public ulong SessionId { get; set; }
    }

    private sealed class VideoCloseResponse
    {
        public bool Closed { get; set; }
        public string? Kind { get; set; }
        public VideoCounters? Counters { get; set; }
        public int FrameBytes { get; set; }
        public int LastWidth { get; set; }
        public int LastHeight { get; set; }
    }

    private sealed class EmptyResponse
    {
    }

    public static Task<LutVideoInfo> ProbeAsync(string ffmpeg, string path, CancellationToken token) => Task.Run(() =>
    {
        var response = NativeBackendHost.Execute<ProbeRequest, ProbeResponse>(
            "player.video.probe",
            new ProbeRequest { Ffmpeg = ffmpeg, Path = path },
            null,
            () => token.IsCancellationRequested ? 1 : 0);
        if (response.Cancelled) throw new OperationCanceledException(token);
        if (response.TimedOut) throw new IOException("FFmpeg 探测视频超时。");
        if (!response.Success || response.Payload is null)
            throw new IOException(response.Error ?? "未读取到有效视频时长。");
        var info = response.Payload;
        return new LutVideoInfo(info.DurationMs, info.Fps, info.HasAudio, info.Width, info.Height);
    }, token);

    public static IAsyncEnumerable<LutVideoFrame> PlayAsync(string ffmpeg, string path, long positionMs,
        CancellationToken token) => PlayAsync(ffmpeg, path, positionMs, token, audioClockMs: null, bufferPool: null, stats: null);

    public static async IAsyncEnumerable<LutVideoFrame> PlayAsync(string ffmpeg, string path, long positionMs,
        [EnumeratorCancellation] CancellationToken token, Func<long?>? audioClockMs = null, LutBufferPool? bufferPool = null,
        LutPreviewPipelineStats? stats = null, int previewWidth = DefaultPreviewWidth,
        int previewHeight = DefaultPreviewHeight, double previewFps = DefaultPreviewFps)
    {
        int width = Math.Max(2, previewWidth);
        int height = Math.Max(2, previewHeight);
        double fps = LutPreviewSizing.NormalizeFps(previewFps);
        token.ThrowIfCancellationRequested();
        long? initialAudioClock = audioClockMs?.Invoke();
        var opened = await Task.Run(() => NativeBackendHost.Execute<OpenRequest, OpenResponse>(
            "player.video.open",
            new OpenRequest
            {
                Ffmpeg = ffmpeg,
                Path = path,
                PositionMs = positionMs,
                PreviewWidth = width,
                PreviewHeight = height,
                PreviewFps = fps,
                InitialAudioClockMs = initialAudioClock
            },
            null,
            () => token.IsCancellationRequested ? 1 : 0)).ConfigureAwait(false);
        if (opened.Cancelled) throw new OperationCanceledException(token);
        if (!opened.Success || opened.Payload is null || opened.Payload.SessionId == 0)
            throw new IOException(opened.Error ?? "FFmpeg 未能连续解码视频。");
        ulong sessionId = opened.Payload.SessionId;

        // C# 侧保留帧池与 UI 帧引用计数：Rust 只累计产出/丢弃/归还事件计数，
        // 这里按累计值差额逐帧租借或归还池缓冲，确保 Produced == Accounted 且 RentCount == ReturnCount。
        long accountedProduced = 0;
        long accountedDroppedChannel = 0;
        long accountedDroppedAudio = 0;
        long accountedWriteFailure = 0;
        long accountedDecodeAbort = 0;
        long accountedDrain = 0;
        int lastBytes = checked(width * height * 4);
        var held = new List<byte[]>();

        void DisposeUnits(long target, ref long accounted, int bytes, Action record)
        {
            while (accounted < target)
            {
                if (held.Count > 0)
                {
                    byte[] buffered = held[^1];
                    held.RemoveAt(held.Count - 1);
                    bufferPool?.Return(buffered);
                }
                else
                {
                    // 与产出计数配对：每个 produced 只租借一次；丢弃帧立即归还，不积压大缓冲。
                    byte[] recycled = bufferPool?.Rent(bytes) ?? new byte[bytes];
                    bufferPool?.Return(recycled);
                    stats?.RecordProduced();
                    accountedProduced++;
                }
                record();
                accounted++;
            }
        }

        void SyncCounters(VideoCounters? counters, int bytes, bool willDeliver)
        {
            if (counters is null) return;
            if (bytes <= 0) bytes = checked(width * height * 4);
            DisposeUnits(counters.DroppedChannel, ref accountedDroppedChannel, bytes, () => { stats?.RecordDroppedByChannel(); });
            DisposeUnits(counters.DroppedAudio, ref accountedDroppedAudio, bytes, () => { stats?.RecordDroppedByAudioCatchUp(); });
            DisposeUnits(counters.ReturnedWriteFailure, ref accountedWriteFailure, bytes, () => { stats?.RecordReturnedOnWriteFailure(); });
            DisposeUnits(counters.ReturnedDecodeAbort, ref accountedDecodeAbort, bytes, () => { stats?.RecordReturnedOnDecodeAbort(); });
            DisposeUnits(counters.ReturnedDrain, ref accountedDrain, bytes, () => { stats?.RecordReturnedOnDrain(); });
            while (accountedProduced < counters.Produced)
            {
                byte[] pixels = bufferPool?.Rent(bytes) ?? new byte[bytes];
                held.Add(pixels);
                stats?.RecordProduced();
                accountedProduced++;
            }
            if (willDeliver && held.Count == 0)
            {
                // 防御性路径：产出计数已由丢弃/归还事件消费完时补记一帧，保持守恒不泄漏。
                byte[] extra = bufferPool?.Rent(bytes) ?? new byte[bytes];
                held.Add(extra);
                stats?.RecordProduced();
                accountedProduced++;
            }
        }

        CancellationTokenSource? pollCts = null;
        Task? pollTask = null;
        if (audioClockMs is not null)
        {
            pollCts = new CancellationTokenSource();
            var pollToken = pollCts.Token;
            var clockSource = audioClockMs;
            pollTask = Task.Run(async () =>
            {
                while (!pollToken.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    try
                    {
                        var clock = NativeBackendHost.Execute<AudioClockRequest, EmptyResponse>(
                            "player.video.audio_clock",
                            new AudioClockRequest { SessionId = sessionId, PositionMs = clockSource() });
                        if (clock.Cancelled || !clock.Success) break;
                    }
                    catch
                    {
                        break;
                    }
                    try { await Task.Delay(10, pollToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            });
        }

        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var next = await Task.Run(() => NativeBackendHost.Execute<NextRequest, NextResponse>(
                    "player.video.next",
                    new NextRequest { SessionId = sessionId },
                    null,
                    () => token.IsCancellationRequested ? 1 : 0)).ConfigureAwait(false);
                if (next.Cancelled) throw new OperationCanceledException(token);
                if (!next.Success || next.Payload is null)
                    throw new IOException(next.Error ?? "FFmpeg 未能连续解码视频。");
                var payload = next.Payload;
                int bytes = payload.FrameBytes > 0 ? payload.FrameBytes : lastBytes;
                lastBytes = bytes;
                bool delivering = string.Equals(payload.Status, "frame", StringComparison.Ordinal);
                SyncCounters(payload.Counters, bytes, delivering);
                if (delivering)
                {
                    byte[] pixels = held[^1];
                    held.RemoveAt(held.Count - 1);
                    if (token.IsCancellationRequested)
                    {
                        bufferPool?.Return(pixels);
                        stats?.RecordReturnedOnCancelAfterRead();
                        token.ThrowIfCancellationRequested();
                        throw new OperationCanceledException(token);
                    }
                    try
                    {
                        NativeBackendHost.CopyPlaybackFrame(sessionId, pixels);
                    }
                    catch
                    {
                        bufferPool?.Return(pixels);
                        stats?.RecordReturnedOnDecodeAbort();
                        throw;
                    }
                    stats?.RecordYielded();
                    yield return new LutVideoFrame(pixels, payload.Width, payload.Height, payload.PositionMs);
                    continue;
                }
                if (string.Equals(payload.Status, "error", StringComparison.Ordinal))
                    throw new IOException(payload.Error ?? "FFmpeg 未能连续解码视频。");
                if (string.Equals(payload.Status, "eof", StringComparison.Ordinal)) break;
                throw new IOException("播放器返回了未知帧状态。");
            }
        }
        finally
        {
            if (pollCts is not null) pollCts.Cancel();
            if (pollTask is not null)
            {
                try { await pollTask.ConfigureAwait(false); } catch { }
            }
            pollCts?.Dispose();
            try
            {
                var closed = NativeBackendHost.Execute<CloseRequest, VideoCloseResponse>(
                    "player.close", new CloseRequest { SessionId = sessionId });
                if (closed.Success && closed.Payload?.Counters is not null)
                {
                    int bytes = closed.Payload.FrameBytes > 0 ? closed.Payload.FrameBytes : lastBytes;
                    SyncCounters(closed.Payload.Counters, bytes, false);
                }
            }
            catch
            {
                // 关闭已尽力收束 Rust 会话；下面归还 C# 尚未处置的租借缓冲。
            }
            while (held.Count > 0)
            {
                byte[] leftover = held[^1];
                held.RemoveAt(held.Count - 1);
                bufferPool?.Return(leftover);
                stats?.RecordReturnedOnDrain();
            }
        }
    }
}
