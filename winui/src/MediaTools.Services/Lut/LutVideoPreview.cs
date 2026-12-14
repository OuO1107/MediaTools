#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using MediaTools.Modules.Sorter.Probing;

namespace MediaTools.Services.Lut;

public sealed record LutVideoFrame(byte[] Rgba, int Width, int Height, long PositionMs);
public sealed record LutVideoInfo(long DurationMs, double Fps);

/// <summary>一次播放只启动一个 FFmpeg。PAM 头带实际旋转、缩放后的尺寸，避免竖片错行。</summary>
public static class LutVideoPreview
{
    private const int PreviewFps = 24;
    private const int MaxSide = LutFrameExtraction.DefaultMaxWidth;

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
            double seconds = 0;
            if (ContainerHeaderProbe.TryProbe(path, out var header) && header.DurationSeconds > 0)
                seconds = header.DurationSeconds;
            else if (duration.Success)
                seconds = double.Parse(duration.Groups[1].Value, CultureInfo.InvariantCulture) * 3600
                    + double.Parse(duration.Groups[2].Value, CultureInfo.InvariantCulture) * 60
                    + double.Parse(duration.Groups[3].Value, CultureInfo.InvariantCulture);
            if (seconds <= 0 || seconds >= TimeSpan.MaxValue.TotalSeconds || !double.IsFinite(seconds))
                throw new IOException("未读取到有效视频时长。" + text[^Math.Min(text.Length, 300)..]);
            double fps = double.TryParse(rate.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                && value is > 0 and <= 1000 ? value : 25;
            return new LutVideoInfo((long)Math.Round(seconds * 1000), fps);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new IOException("FFmpeg 探测视频超时。"); }
        finally { Stop(process); }
    }, token);

    public static async IAsyncEnumerable<LutVideoFrame> PlayAsync(string ffmpeg, string path, long positionMs,
        [EnumeratorCancellation] CancellationToken token)
    {
        // 解码与绘制独立。渲染跟不上时只取最新帧，既不积压，也不让上一帧阻塞界面操作。
        var frames = Channel.CreateBounded<LutVideoFrame>(new BoundedChannelOptions(1)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
        });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var producer = Task.Run(async () =>
        {
            try { await DecodeAsync(ffmpeg, path, positionMs, frames.Writer, stop.Token); frames.Writer.TryComplete(); }
            catch (Exception error) { frames.Writer.TryComplete(error); }
        });
        try
        {
            await foreach (var frame in frames.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                yield return frame;
            }
        }
        finally { await stop.CancelAsync().ConfigureAwait(false); await producer.ConfigureAwait(false); }
    }

    private static async Task DecodeAsync(string ffmpeg, string path, long positionMs,
        ChannelWriter<LutVideoFrame> writer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string scale = $"fps={PreviewFps},scale='min({MaxSide},iw)':'min({MaxSide},ih)':force_original_aspect_ratio=decrease:force_divisible_by=2";
        using var process = Start(ffmpeg, "-nostdin", "-hide_banner", "-loglevel", "error", "-err_detect", "ignore_err",
            "-fflags", "+discardcorrupt+genpts", "-ss", (positionMs / 1000.0).ToString("0.000", CultureInfo.InvariantCulture),
            "-i", path, "-map", "0:V:0", "-an", "-sn", "-dn", "-vf", scale, "-threads", "1",
            "-pix_fmt", "rgba", "-c:v", "pam", "-f", "image2pipe", "pipe:1");
        var errors = process.StandardError.ReadToEndAsync();
        using var output = new BufferedStream(process.StandardOutput.BaseStream, 65536);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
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
                long offset = (long)Math.Round(index * 1000.0 / PreviewFps);
                var frame = ReadFrame(output, positionMs + offset);
                if (frame is null) break;
                if (!clock.IsRunning) clock.Start();
                long delay = offset - clock.ElapsedMilliseconds;
                if (delay > 0) await Task.Delay((int)delay, token);
                writer.TryWrite(frame);
                index++;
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

    private static LutVideoFrame? ReadFrame(Stream output, long position)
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
                || width is < 1 or > MaxSide || height is < 1 or > MaxSide) break;
            byte[] rgba = GC.AllocateUninitializedArray<byte>(width * height * 4);
            output.ReadExactly(rgba);
            return new LutVideoFrame(rgba, width, height, position);
        }
        throw new InvalidDataException("FFmpeg 返回的视频帧格式无效。");
    }
}
