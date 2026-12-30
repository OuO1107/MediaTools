#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using MediaTools.Modules.Sorter.Probing;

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

/// <summary>一次播放只启动一个 FFmpeg。PAM 头带实际旋转、缩放后的尺寸，避免竖片错行。</summary>
public static class LutVideoPreview
{
    private const int DefaultPreviewWidth = 900;
    private const int DefaultPreviewHeight = 900;
    private const double DefaultPreviewFps = 24;
    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_ALL_ACCESS = 0x1F0003;
    private const uint WAIT_OBJECT_0 = 0;

    private static Process Start(string ffmpeg, params string[] arguments)
    {
        var start = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new IOException("无法启动 FFmpeg。");
    }

    private static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(3000);
            }
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    public static Task<LutVideoInfo> ProbeAsync(string ffmpeg, string path, CancellationToken token) => Task.Run(async () =>
    {
        // 只读取输入流描述，不解码整条素材。-v error 会隐藏时长和帧率。
        using var process = Start(ffmpeg, "-nostdin", "-hide_banner", "-i", path,
            "-map", "0:V:0", "-t", "0", "-c", "copy", "-f", "null", "-");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            string text = await errors;
            var duration = Regex.Match(text, @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)");
            var rate = Regex.Match(text, @"Video:[^\r\n]*?([\d.]+) fps\b");
            bool hasAudio = Regex.IsMatch(text, @"Stream\s+#\d+:\d+.*?:\s*Audio:", RegexOptions.CultureInvariant);
            bool hasHeader = ContainerHeaderProbe.TryProbe(path, out var header);
            double seconds = 0;
            if (hasHeader && header.DurationSeconds > 0)
                seconds = header.DurationSeconds;
            else if (duration.Success)
                seconds = double.Parse(duration.Groups[1].Value, CultureInfo.InvariantCulture) * 3600
                    + double.Parse(duration.Groups[2].Value, CultureInfo.InvariantCulture) * 60
                    + double.Parse(duration.Groups[3].Value, CultureInfo.InvariantCulture);
            if (seconds <= 0 || seconds >= TimeSpan.MaxValue.TotalSeconds || !double.IsFinite(seconds))
                throw new IOException("未读取到有效视频时长。" + text[^Math.Min(text.Length, 300)..]);
            double fps = double.TryParse(rate.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                && double.IsFinite(value) && value is > 0 and <= 1000 ? LutPreviewSizing.NormalizeFps(value) : 25;
            int width = 0, height = 0;
            if (hasHeader && header.Width > 0 && header.Height > 0)
            {
                width = header.DisplayWidth > 0 ? header.DisplayWidth : header.Width;
                height = header.DisplayHeight > 0 ? header.DisplayHeight : header.Height;
                if (Math.Abs(header.Rotation) % 180 == 90) (width, height) = (height, width);
            }
            if (width <= 0 || height <= 0)
            {
                Match videoLine = Regex.Match(text, @"Video:[^\r\n]*");
                Match size = Regex.Match(videoLine.Value, @"\b(\d{2,5})x(\d{2,5})\b", RegexOptions.CultureInvariant);
                if (size.Success
                    && int.TryParse(size.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedWidth)
                    && int.TryParse(size.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedHeight)
                    && parsedWidth > 0 && parsedHeight > 0)
                {
                    width = parsedWidth;
                    height = parsedHeight;
                }
                Match rotation = Regex.Match(text, @"displaymatrix: rotation of\s+(-?[\d.]+)\s+degrees", RegexOptions.CultureInvariant);
                if (rotation.Success
                    && double.TryParse(rotation.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double degrees)
                    && Math.Abs(degrees) % 180 is > 45 and < 135)
                    (width, height) = (height, width);
            }
            return new LutVideoInfo((long)Math.Round(seconds * 1000), fps, hasAudio, width, height);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new IOException("FFmpeg 探测视频超时。"); }
        finally { Stop(process); }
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
        // 解码与绘制独立。渲染跟不上时只取最新帧，既不积压，也不让上一帧阻塞界面操作。
        // 每个 pooled frame 的所有权只转移一次：TryWrite 接受后归 channel，itemDropped 回调归还被淘汰帧；
        // TryRead 后、yield 前取消或异常时归还；yield 之后的所有权交给消费者，绝不在 PlayAsync 中提前回收。
        var frames = Channel.CreateBounded<LutVideoFrame>(new BoundedChannelOptions(1)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
        }, frame =>
        {
            stats?.RecordDroppedByChannel();
            bufferPool?.Return(frame.Rgba);
        });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var producer = Task.Run(async () =>
        {
            try
            {
                await DecodeAsync(ffmpeg, path, positionMs, frames.Writer, stop.Token, audioClockMs, bufferPool,
                    stats, width, height, fps).ConfigureAwait(false);
                frames.Writer.TryComplete();
            }
            catch (Exception error) { frames.Writer.TryComplete(error); }
        });
        try
        {
            while (await frames.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                while (frames.Reader.TryRead(out var frame))
                {
                    if (token.IsCancellationRequested)
                    {
                        bufferPool?.Return(frame.Rgba);
                        stats?.RecordReturnedOnCancelAfterRead();
                        token.ThrowIfCancellationRequested();
                    }
                    stats?.RecordYielded();
                    yield return frame;
                }
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await producer.ConfigureAwait(false);
            // 释放通道中可能尚未被消费的残留帧缓冲（生产者已结束，不再有并发写入）。
            while (frames.Reader.TryRead(out var leftover))
            {
                bufferPool?.Return(leftover.Rgba);
                stats?.RecordReturnedOnDrain();
            }
        }
    }

    private static async Task DecodeAsync(string ffmpeg, string path, long positionMs,
        ChannelWriter<LutVideoFrame> writer, CancellationToken token, Func<long?>? audioClockMs, LutBufferPool? bufferPool,
        LutPreviewPipelineStats? stats, int previewWidth, int previewHeight, double previewFps)
    {
        token.ThrowIfCancellationRequested();
        string scale = "fps=" + previewFps.ToString("0.###", CultureInfo.InvariantCulture) + ","
            + LutPreviewSizing.BuildContainFilter(previewWidth, previewHeight);
        using var process = Start(ffmpeg, "-nostdin", "-hide_banner", "-loglevel", "error", "-err_detect", "ignore_err",
            "-fflags", "+discardcorrupt+genpts", "-ss", (positionMs / 1000.0).ToString("0.000", CultureInfo.InvariantCulture),
            "-i", path, "-map", "0:V:0", "-an", "-sn", "-dn", "-vf", scale, "-threads", "0",
            "-pix_fmt", "rgba", "-c:v", "pam", "-f", "image2pipe", "pipe:1");
        var errors = process.StandardError.ReadToEndAsync();
        using var output = new BufferedStream(process.StandardOutput.BaseStream, 65536);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var pacer = new HighResPacer();
        // 匿名管道可能阻塞。取消仅投递终止请求，退出时等待自己的回调收尾，再释放进程句柄。
        Task? stopping = null;
        var registration = timeout.Token.Register(() => stopping = Task.Run(() => Stop(process)));
        try
        {
            var clock = new Stopwatch();
            long index = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                long offset = (long)Math.Round(index * 1000.0 / previewFps);
                long targetPos = positionMs + offset;
                var frame = ReadFrame(output, targetPos, bufferPool, previewWidth, previewHeight);
                if (frame is null) break;
                stats?.RecordProduced();
                bool ownsFrame = true;
                try
                {
                    if (!clock.IsRunning) clock.Start();

                    // 优先跟随真实音频主时钟；无音频时用高精度等待定时器替代 15.6ms 粒度的 Task.Delay。
                    long? audioPos = audioClockMs?.Invoke();
                    double waitMs = audioPos.HasValue
                        ? targetPos - audioPos.Value
                        : offset - clock.Elapsed.TotalMilliseconds;
                    if (waitMs >= 0.5)
                    {
                        pacer.Wait(Math.Min(waitMs, 250.0), token);
                    }
                    else if (audioPos.HasValue && waitMs < -80.0 && index > 0)
                    {
                        // 视频明显落后于音频时跳过本帧以快速追齐音画。
                        bufferPool?.Return(frame.Rgba);
                        ownsFrame = false;
                        stats?.RecordDroppedByAudioCatchUp();
                        index++;
                        continue;
                    }
                    token.ThrowIfCancellationRequested();
                    if (writer.TryWrite(frame))
                    {
                        ownsFrame = false;
                    }
                    else
                    {
                        bufferPool?.Return(frame.Rgba);
                        ownsFrame = false;
                        stats?.RecordReturnedOnWriteFailure();
                    }
                    index++;
                }
                finally
                {
                    if (ownsFrame)
                    {
                        bufferPool?.Return(frame.Rgba);
                        stats?.RecordReturnedOnDecodeAbort();
                    }
                }
            }
            await process.WaitForExitAsync(timeout.Token);
            string message = await errors;
            if (index == 0 || process.ExitCode != 0)
                throw new IOException("FFmpeg 未能连续解码视频。" + message[^Math.Min(400, message.Length)..]);
        }
        catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (Exception) when (timeout.IsCancellationRequested) { throw new IOException("FFmpeg 读取视频帧超时。"); }
        finally
        {
            await registration.DisposeAsync().ConfigureAwait(false);
            if (stopping is not null) await stopping.ConfigureAwait(false);
            else Stop(process);
        }
    }

    private static LutVideoFrame? ReadFrame(Stream output, long position, LutBufferPool? bufferPool,
        int previewWidth, int previewHeight)
    {
        Span<byte> header = stackalloc byte[256];
        for (int i = 0; i < header.Length; i++)
        {
            int next = output.ReadByte();
            if (next < 0 && i == 0) return null;
            if (next < 0) throw new EndOfStreamException("视频帧头不完整。");
            header[i] = (byte)next;
            if (next != '\n' || !header[..(i + 1)].EndsWith("ENDHDR\n"u8)) continue;
            var fields = Encoding.ASCII.GetString(header[..(i + 1)]).Split('\n');
            if (fields.Length < 7 || fields[0] != "P7" || !fields[1].StartsWith("WIDTH ", StringComparison.Ordinal)
                || !fields[2].StartsWith("HEIGHT ", StringComparison.Ordinal) || fields[3] != "DEPTH 4" || fields[4] != "MAXVAL 255"
                || !int.TryParse(fields[1].AsSpan(6), out int width) || !int.TryParse(fields[2].AsSpan(7), out int height)
                || width < 1 || height < 1 || width > previewWidth || height > previewHeight) break;
            int length = width * height * 4;
            byte[] rgba = bufferPool is not null ? bufferPool.Rent(length) : GC.AllocateUninitializedArray<byte>(length);
            try
            {
                // 4K RGBA 单帧约 32 MiB，Windows 匿名管道在整帧大请求下吞吐明显下降。
                const int chunkBytes = 1024 * 1024;
                for (int offset = 0; offset < length; offset += chunkBytes)
                    output.ReadExactly(rgba.AsSpan(offset, Math.Min(chunkBytes, length - offset)));
                return new LutVideoFrame(rgba, width, height, position);
            }
            catch
            {
                bufferPool?.Return(rgba);
                throw;
            }
        }
        throw new InvalidDataException("FFmpeg 返回的视频帧格式无效。");
    }

    /// <summary>
    /// Windows 高精度等待定时器（CREATE_WAITABLE_TIMER_HIGH_RESOLUTION），不改全局系统时钟精度，
    /// 消除 Task.Delay 按 15.625ms 量子睡眠造成的 46.5ms/46.5ms/31.0ms 抖动。
    /// </summary>
    private sealed class HighResPacer : IDisposable
    {
        private nint _timer;

        public HighResPacer()
        {
            if (OperatingSystem.IsWindows())
            {
                _timer = CreateWaitableTimerExW(0, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
                if (_timer == 0)
                    _timer = CreateWaitableTimerExW(0, null, 0, TIMER_ALL_ACCESS);
            }
        }

        public void Wait(double milliseconds, CancellationToken token)
        {
            if (milliseconds <= 0) return;
            if (_timer == 0)
            {
                if (token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(milliseconds)))
                    throw new OperationCanceledException(token);
                return;
            }
            // 以 2ms 分段等待或直接等完整周期后检查取消（用 CancelWaitableTimer 或短周期切片，确保暂停响应 <= 10ms）。
            double remaining = milliseconds;
            while (remaining > 0.25)
            {
                token.ThrowIfCancellationRequested();
                double slice = Math.Min(remaining, 10.0);
                long dueTime100ns = -(long)Math.Round(slice * 10_000.0);
                if (dueTime100ns >= 0) break;
                if (!SetWaitableTimer(_timer, ref dueTime100ns, 0, 0, 0, false))
                {
                    if (token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(slice)))
                        throw new OperationCanceledException(token);
                }
                else
                {
                    // 同时等 timer 与取消令牌，避免阻塞暂停/关闭。
                    long startTicks = Stopwatch.GetTimestamp();
                    uint index = WaitForSingleObject(_timer, (uint)Math.Ceiling(slice) + 5);
                    if (index != WAIT_OBJECT_0)
                        token.ThrowIfCancellationRequested();
                    double elapsed = (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;
                    remaining -= elapsed;
                    continue;
                }
                remaining -= slice;
            }
        }

        public void Dispose()
        {
            nint handle = Interlocked.Exchange(ref _timer, 0);
            if (handle != 0) CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWaitableTimerExW(nint lpTimerAttributes, string? lpTimerName, uint dwFlags, uint dwDesiredAccess);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(nint hTimer, ref long lpDueTime, int lPeriod, nint pfnCompletionRoutine, nint lpArgToCompletionRoutine, [MarshalAs(UnmanagedType.Bool)] bool fResume);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);
}
