using System.Diagnostics;
using System.Security.Cryptography;
using MediaTools.Services.Lut;

internal static class Playback
{
    // 同一生产读帧器，仅限制底层管道单次请求上限，比较无时钟、无 GPU 的吞吐。
    public static object ReadPipe(string input, string ffmpeg, int limit, bool verify)
    {
        const int width = 3840, height = 2160;
        var read = typeof(LutVideoPreview).GetMethod("ReadFrame",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .CreateDelegate<Func<Stream, long, LutBufferPool, int, int, LutVideoFrame?>>();
        var start = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "-nostdin", "-hide_banner", "-loglevel", "error", "-err_detect", "ignore_err",
                "-fflags", "+discardcorrupt+genpts", "-ss", "0.000", "-i", Path.Combine(input, "p30.mp4"),
                "-map", "0:V:0", "-an", "-sn", "-dn", "-frames:v", "120", "-vf",
                "fps=30," + LutPreviewSizing.BuildContainFilter(width, height), "-threads", "0",
                "-pix_fmt", "rgba", "-c:v", "pam", "-f", "image2pipe", "pipe:1" }
        };
        var pool = new LutBufferPool();
        var clock = Stopwatch.StartNew();
        using var child = Process.Start(start)!;
        var errors = child.StandardError.ReadToEndAsync();
        Stream pipe = child.StandardOutput.BaseStream;
        if (limit > 0) pipe = new CappedRead(pipe, limit);
        using var output = new BufferedStream(pipe, 65536);
        int frames = 0;
        long bytes = 0;
        var hashes = new List<string>();
        while (read(output, frames, pool, width, height) is { } frame)
        {
            if (verify) hashes.Add(Convert.ToHexString(SHA256.HashData(frame.Rgba)));
            bytes += frame.Rgba.Length;
            frames++;
            pool.Return(frame.Rgba);
        }
        child.WaitForExit();
        clock.Stop();
        if (child.ExitCode != 0 || frames != 120 || bytes != 120L * width * height * 4)
            throw new InvalidDataException(errors.Result);
        return new { limit, frames, bytes, hashes, ms = clock.Elapsed.TotalMilliseconds, fps = frames / clock.Elapsed.TotalSeconds };
    }

    private sealed class CappedRead(Stream source, int limit) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count) => source.Read(buffer, offset, Math.Min(limit, count));
        public override int Read(Span<byte> buffer) => source.Read(buffer[..Math.Min(limit, buffer.Length)]);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public static async Task<object> Measure(string input, string tools, string ffmpeg, string[] args, CancellationToken token)
    {
        int fps = int.Parse(args[2]);
        int width = int.Parse(args[3]);
        int height = width * 9 / 16;
        bool grade = args[4] == "lut";
        var path = Path.Combine(input, $"p{fps}.mp4");
        var lut = CubeLut.Load(Path.Combine(input, "warm-grade.cube"));
        var pool = new LutBufferPool();
        var stats = new LutPreviewPipelineStats();
        var frames = new List<object>();
        var backend = "";
        var hw = "";
        var clock = new Stopwatch();
        await using var renderer = new LutFrameRenderer();
        async Task Record(LutVideoFrame frame, double acquisitionMs)
        {
            double arrived = clock.Elapsed.TotalMilliseconds;
            if (grade)
            {
                var rendered = await renderer.RenderAsync(frame, lut, LutPreviewSettings.Default, true, token, null, true);
                backend = rendered.Backend;
                renderer.ReturnFrameBuffers(rendered);
            }
            pool.Return(frame.Rgba);
            frames.Add(new { frame.PositionMs, arrived, acquisitionMs, renderMs = clock.Elapsed.TotalMilliseconds - arrived });
        }
        clock.Start();
        if (args[1] == "mpv")
        {
            await using var player = MpvSoftwarePlayer.Open(Path.Combine(tools, "libmpv-2.dll"), path, width, height, 0, token);
            while (!player.EofReached)
            {
                token.ThrowIfCancellationRequested();
                double before = clock.Elapsed.TotalMilliseconds;
                if (!player.RenderIfReady(true, out var ready)) throw new InvalidDataException();
                if (!ready)
                {
                    await Task.Run(() => player.WaitForUpdate(15, token), token);
                    continue;
                }
                hw = player.HwdecCurrent;
                _ = player.VideoOutput;
                long position = player.PositionMs;
                var pixels = player.CopyPixels(pool);
                await Record(new(pixels, width, height, position), clock.Elapsed.TotalMilliseconds - before);
                if (position >= 6000) break;
            }
        }
        else
        {
            await foreach (var frame in LutVideoPreview.PlayAsync(ffmpeg, path, 0, token, null, pool, stats, width, height, fps))
            {
                await Record(frame, 0);
                if (frame.PositionMs >= 6000) break;
            }
        }
        if (frames.Count < 2 || pool.OutstandingCount != 0 || pool.DuplicateReturnCount != 0) throw new InvalidDataException();
        return new { width, height, fps, grade, hw, backend, stats.Produced, stats.DroppedTotal, frames };
    }
}
