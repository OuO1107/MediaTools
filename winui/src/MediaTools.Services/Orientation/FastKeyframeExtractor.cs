#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen;
using FFmpeg.AutoGen.Bindings.DynamicallyLoaded;

namespace MediaTools.Services.Orientation;

public sealed record KeyframeResult(int Width, int Height, byte[] Rgb, double TimestampSeconds,
    string Decoder, string RuntimeDirectory);

/// <summary>定位 FFmpeg shared runtime；拒绝运行库缺失时自动启动 ffmpeg.exe。</summary>
public sealed unsafe class FastKeyframeExtractor
{
    private readonly string? _runtimeDirectory;
    private readonly Action<string>? _log;
    private readonly string? _ffmpegExecutable;
    private readonly string? _ffprobeExecutable;
    private bool _initialized;
    private static readonly string[] Libraries = { "avcodec-62.dll", "avformat-62.dll", "avutil-60.dll", "swscale-9.dll" };

    public FastKeyframeExtractor(string? runtimeDirectory = null, Action<string>? log = null,
        string? ffmpegPath = null, string? ffprobePath = null)
    {
        _runtimeDirectory = LocateRuntime(runtimeDirectory);
        _log = log;
        _ffmpegExecutable = ffmpegPath ?? LocateExecutable("ffmpeg.exe");
        _ffprobeExecutable = ffprobePath ?? LocateExecutable("ffprobe.exe");
        if (_runtimeDirectory is not null)
        {
            try
            {
                FFmpeg.AutoGen.Bindings.DynamicallyLoaded.DynamicallyLoadedBindings.LibrariesPath = _runtimeDirectory;
                FFmpeg.AutoGen.Bindings.DynamicallyLoaded.DynamicallyLoadedBindings.ThrowErrorIfFunctionNotFound = true;
                FFmpeg.AutoGen.Bindings.DynamicallyLoaded.DynamicallyLoadedBindings.Initialize();
                _ = ffmpeg.av_version_info();
                _initialized = true;
            }
            catch (Exception error)
            {
                _log?.Invoke("FFmpeg shared runtime 不完整，安全停用原生解码：" + error.Message);
            }
        }
    }

    public bool IsAvailable => _initialized;
    public string? RuntimeDirectory => IsAvailable ? _runtimeDirectory : null;

    public static string? LocateRuntime(string? configured = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured)) candidates.Add(Path.GetFullPath(configured));
        string? executable = Environment.GetEnvironmentVariable("FFMPEG_SHARED_DIR");
        if (!string.IsNullOrWhiteSpace(executable)) candidates.Add(Path.GetFullPath(executable));
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (path is not null)
            foreach (string entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)) candidates.Add(entry);
        foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            if (Libraries.All(name => File.Exists(Path.Combine(candidate, name)))) return candidate;
        string applicationRuntime = Path.Combine(AppContext.BaseDirectory, "ffmpeg-shared");
        if (Libraries.All(name => File.Exists(Path.Combine(applicationRuntime, name)))) return applicationRuntime;
        return null;
    }

    public KeyframeResult Extract(string videoPath, double fraction, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (fraction is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(fraction));
        if (!IsAvailable) return ExtractWithExecutable(videoPath, fraction, cancellation);
        AVFormatContext* format = null;
        AVCodecContext* codec = null;
        AVPacket* packet = null;
        AVFrame* frame = null;
        AVFrame* scaled = null;
        SwsContext* scaler = null;
        AVDictionary* options = null;
        try
        {
            ffmpeg.avformat_network_init();
            int status = ffmpeg.avformat_open_input(&format, videoPath, null, null);
            if (status < 0) throw new IOException("无法打开媒体容器：" + status);
            if (ffmpeg.avformat_find_stream_info(format, null) < 0) throw new IOException("无法读取媒体流信息。");
            int streamIndex = -1;
            for (int index = 0; index < format->nb_streams; index++)
                if (format->streams[index]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO) { streamIndex = index; break; }
            if (streamIndex < 0) throw new IOException("文件没有视频流。");
            AVStream* stream = format->streams[streamIndex];
            AVCodec* decoder = ffmpeg.avcodec_find_decoder(stream->codecpar->codec_id);
            if (decoder == null) throw new IOException("没有匹配的视频解码器。");
            codec = ffmpeg.avcodec_alloc_context3(decoder);
            if (codec == null || ffmpeg.avcodec_parameters_to_context(codec, stream->codecpar) < 0)
                throw new IOException("无法创建视频解码上下文。");
            codec->flags2 |= ffmpeg.AV_CODEC_FLAG2_FAST;
            codec->skip_frame = AVDiscard.AVDISCARD_NONKEY;
            codec->skip_loop_filter = AVDiscard.AVDISCARD_ALL;
            ffmpeg.av_dict_set(&options, "skip_frame", "nonkey", 0);
            ffmpeg.av_dict_set(&options, "skip_loop_filter", "all", 0);
            if (ffmpeg.avcodec_open2(codec, decoder, &options) < 0) throw new IOException("无法打开视频解码器。");
            long target = (long)(stream->duration * fraction);
            if (ffmpeg.av_seek_frame(format, streamIndex, target, ffmpeg.AVSEEK_FLAG_BACKWARD) < 0)
                throw new IOException("无法定位关键帧。");
            ffmpeg.avcodec_flush_buffers(codec);
            packet = ffmpeg.av_packet_alloc(); frame = ffmpeg.av_frame_alloc(); scaled = ffmpeg.av_frame_alloc();
            if (packet == null || frame == null || scaled == null) throw new OutOfMemoryException("无法分配视频帧缓冲区。");
            int width = 384, height = 384;
            scaled->format = (int)AVPixelFormat.AV_PIX_FMT_RGB24; scaled->width = width; scaled->height = height;
            if (ffmpeg.av_frame_get_buffer(scaled, 1) < 0) throw new IOException("无法分配缩放后帧缓冲区。");
            scaler = ffmpeg.sws_getContext(codec->width, codec->height, codec->pix_fmt, width, height,
                AVPixelFormat.AV_PIX_FMT_RGB24, (int)SwsFlags.SWS_FAST_BILINEAR, null, null, null);
            if (scaler == null) throw new IOException("无法创建像素缩放器。");
            while (!cancellation.IsCancellationRequested && ffmpeg.av_read_frame(format, packet) >= 0)
            {
                if (packet->stream_index == streamIndex && ffmpeg.avcodec_send_packet(codec, packet) >= 0
                    && ffmpeg.avcodec_receive_frame(codec, frame) >= 0)
                {
                    ffmpeg.sws_scale(scaler, frame->data, frame->linesize, 0, codec->height, scaled->data, scaled->linesize);
                    byte[] rgb = new byte[width * height * 3];
                    fixed (byte* destination = rgb)
                        for (int row = 0; row < height; row++) Buffer.MemoryCopy(scaled->data[0] + row * scaled->linesize[0], destination + row * width * 3, width * 3, width * 3);
                    byte[] lookup = CreateSLogLookupTable();
                    for (int index = 0; index < rgb.Length; index++) rgb[index] = lookup[rgb[index]];
                    return new KeyframeResult(width, height, rgb, frame->best_effort_timestamp * ffmpeg.av_q2d(stream->time_base), "FFmpeg.AutoGen CPU", _runtimeDirectory!);
                }
                ffmpeg.av_packet_unref(packet);
            }
            cancellation.ThrowIfCancellationRequested();
            throw new IOException("目标位置未解出关键帧。");
        }
        finally
        {
            if (scaler != null) ffmpeg.sws_freeContext(scaler);
            if (packet != null) ffmpeg.av_packet_free(&packet);
            if (frame != null) ffmpeg.av_frame_free(&frame);
            if (scaled != null) ffmpeg.av_frame_free(&scaled);
            if (codec != null) ffmpeg.avcodec_free_context(&codec);
            if (format != null) ffmpeg.avformat_close_input(&format);
            ffmpeg.av_dict_free(&options);
        }
    }

    public byte[] CreateSLogLookupTable()
    {
        var table = new byte[256];
        for (int index = 0; index < table.Length; index++)
        {
            double input = index / 255.0;
            double slog = input <= 0.616596 ? (input * input / 0.432699) - 0.037584 : Math.Pow(10, (input - 0.616596) / 0.432699) * 0.9 - 0.099296;
            double expanded = Math.Clamp((slog - 0.02) / 0.9, 0, 1);
            table[index] = (byte)Math.Round(expanded * 255);
        }
        return table;
    }

    private KeyframeResult ExtractWithExecutable(string videoPath, double fraction, CancellationToken cancellation)
    {
        if (_ffmpegExecutable is null) throw new DllNotFoundException("FFmpeg shared DLL 和 ffmpeg.exe 均未找到。");
        double duration = ProbeDuration(videoPath, cancellation);
        var start = new ProcessStartInfo(_ffmpegExecutable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        string[] arguments = { "-nostdin", "-v", "error", "-noautorotate", "-skip_frame", "nokey", "-ss", (duration * fraction).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture), "-i", Path.GetFullPath(videoPath), "-frames:v", "1", "-vf", "scale=384:384", "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1" };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        process.Start();
        using var output = new MemoryStream();
        Task stderrCopy = process.StandardError.BaseStream.CopyToAsync(Stream.Null, cancellation);
        byte[] buffer = new byte[48 * 1024];
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            int count = process.StandardOutput.BaseStream.Read(buffer, 0, buffer.Length);
            if (count == 0) break;
            output.Write(buffer, 0, count);
        }
        process.WaitForExit(); stderrCopy.GetAwaiter().GetResult();
        if (process.ExitCode != 0 || output.Length != 384 * 384 * 3) throw new IOException("ffmpeg 单关键帧兜底失败，退出码 " + process.ExitCode);
        byte[] rgb = output.ToArray();
        byte[] lookup = CreateSLogLookupTable();
        for (int index = 0; index < rgb.Length; index++) rgb[index] = lookup[rgb[index]];
        return new KeyframeResult(384, 384, rgb, duration * fraction, "ffmpeg.exe CPU single keyframe", Path.GetDirectoryName(_ffmpegExecutable)!);
    }

    private double ProbeDuration(string videoPath, CancellationToken cancellation)
    {
        string? probe = _ffprobeExecutable;
        if (probe is null) throw new FileNotFoundException("关键帧兜底需要 PATH 中可用的 ffprobe.exe。");
        var start = new ProcessStartInfo(probe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "-v", "error", "-show_entries", "format=duration", "-of", "default=nw=1:nk=1", Path.GetFullPath(videoPath) }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("无法启动 ffprobe.exe。");
        string text = process.StandardOutput.ReadToEnd(); process.WaitForExit(); cancellation.ThrowIfCancellationRequested();
        if (process.ExitCode != 0 || !double.TryParse(text.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double duration)) throw new IOException("无法读取视频时长。");
        return duration;
    }

    private static string? LocateExecutable(string name)
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (path is null) return null;
        foreach (string directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        { string candidate = Path.Combine(directory, name); if (File.Exists(candidate)) return candidate; }
        return null;
    }
    public void Dispose() { _initialized = false; }
}
