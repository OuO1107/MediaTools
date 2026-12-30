using System.Diagnostics;
using MediaTools.Services.Lut;

internal static class Playback
{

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
