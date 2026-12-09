#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FFmpeg.AutoGen;

namespace MediaTools.Services.Orientation;

public sealed record KeyframeResult(int Width, int Height, byte[] Rgb, double TimestampSeconds,
    string Decoder, string RuntimeDirectory);

/// <summary>定位 FFmpeg shared runtime；拒绝运行库缺失时自动启动 ffmpeg.exe。</summary>
public sealed unsafe class FastKeyframeExtractor
{
    private readonly string? _runtimeDirectory;
    private readonly Action<string>? _log;
    private bool _initialized;
    private static readonly string[] Libraries = { "avcodec-62.dll", "avformat-62.dll", "avutil-60.dll", "swscale-9.dll", "swresample-6.dll" };

    public FastKeyframeExtractor(string? runtimeDirectory = null, Action<string>? log = null,
        string? ffmpegPath = null, string? ffprobePath = null)
    {
        _runtimeDirectory = LocateRuntime(runtimeDirectory);
        _log = log;
        if (_runtimeDirectory is not null)
        {
            try
            {
                ffmpeg.RootPath = _runtimeDirectory;
                _ = ffmpeg.av_version_info();
                _initialized = true;
            }
            catch (Exception error)
            {
                _log?.Invoke("FFmpeg shared runtime 不完整，安全停用原生解码：" + error);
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
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "ffmpeg-shared"));
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (path is not null)
            foreach (string entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)) candidates.Add(entry);
        foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            if (Libraries.All(name => File.Exists(Path.Combine(candidate, name)))) return candidate;
        return null;
    }

    public KeyframeResult Extract(string videoPath, double fraction, CancellationToken cancellation = default, bool applySlog = false)
    {
        cancellation.ThrowIfCancellationRequested();
        if (fraction is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(fraction));
        if (!IsAvailable) throw new DllNotFoundException("缺少完整的 FFmpeg shared 运行库，无法在进程内抽帧。");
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
            status = ffmpeg.avcodec_open2(codec, decoder, &options);
            if (status < 0) throw new IOException("无法打开视频解码器：" + status);
            long target = (long)(stream->duration * fraction);
            if (ffmpeg.av_seek_frame(format, streamIndex, target, ffmpeg.AVSEEK_FLAG_BACKWARD) < 0)
                throw new IOException("无法定位关键帧。");
            ffmpeg.avcodec_flush_buffers(codec);
            packet = ffmpeg.av_packet_alloc(); frame = ffmpeg.av_frame_alloc(); scaled = ffmpeg.av_frame_alloc();
            if (packet == null || frame == null || scaled == null) throw new OutOfMemoryException("无法分配视频帧缓冲区。");
            int width = 384, height = 384;
            scaled->format = (int)AVPixelFormat.AV_PIX_FMT_RGB24; scaled->width = width; scaled->height = height;
            if (ffmpeg.av_frame_get_buffer(scaled, 1) < 0) throw new IOException("无法分配缩放后帧缓冲区。");
            bool draining = false;
            while (!cancellation.IsCancellationRequested)
            {
                if (!draining)
                {
                    status = ffmpeg.av_read_frame(format, packet);
                    if (status == ffmpeg.AVERROR_EOF)
                    {
                        draining = true;
                        status = ffmpeg.avcodec_send_packet(codec, null);
                    }
                    else if (status < 0) throw new IOException("读取视频包失败：" + status);
                    else
                    {
                        if (packet->stream_index != streamIndex) { ffmpeg.av_packet_unref(packet); continue; }
                        status = ffmpeg.avcodec_send_packet(codec, packet);
                        ffmpeg.av_packet_unref(packet);
                    }
                    if (status < 0) throw new IOException("提交视频包失败：" + status);
                }
                status = ffmpeg.avcodec_receive_frame(codec, frame);
                if (status == ffmpeg.AVERROR_EOF) break;
                if (status == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    if (draining) break;
                    continue;
                }
                if (status < 0) throw new IOException("解码关键帧失败：" + status);
                {
                    AVPixelFormat sourceFormat = (AVPixelFormat)frame->format;
                    AVPixelFormat scaleFormat = sourceFormat switch
                    {
                        AVPixelFormat.AV_PIX_FMT_YUVJ420P => AVPixelFormat.AV_PIX_FMT_YUV420P,
                        AVPixelFormat.AV_PIX_FMT_YUVJ422P => AVPixelFormat.AV_PIX_FMT_YUV422P,
                        AVPixelFormat.AV_PIX_FMT_YUVJ444P => AVPixelFormat.AV_PIX_FMT_YUV444P,
                        AVPixelFormat.AV_PIX_FMT_YUVJ440P => AVPixelFormat.AV_PIX_FMT_YUV440P,
                        _ => sourceFormat
                    };
                    scaler = ffmpeg.sws_getContext(frame->width, frame->height, scaleFormat, width, height,
                        AVPixelFormat.AV_PIX_FMT_RGB24, (int)SwsFlags.SWS_FAST_BILINEAR, null, null, null);
                    if (scaler == null) throw new IOException("无法创建像素缩放器。");
                    int colorspace = frame->colorspace == AVColorSpace.AVCOL_SPC_UNSPECIFIED ? ffmpeg.SWS_CS_DEFAULT : (int)frame->colorspace;
                    int* coefficients = ffmpeg.sws_getCoefficients(colorspace);
                    var table = new int_array4();
                    for (uint index = 0; index < 4; index++) table[index] = coefficients[index];
                    int fullRange = scaleFormat != sourceFormat || frame->color_range == AVColorRange.AVCOL_RANGE_JPEG ? 1 : 0;
                    if (ffmpeg.sws_setColorspaceDetails(scaler, in table, fullRange, in table, 1, 0, 1 << 16, 1 << 16) < 0)
                        throw new IOException("无法设置像素色彩范围。");
                    if (ffmpeg.sws_scale(scaler, frame->data, frame->linesize, 0, frame->height, scaled->data, scaled->linesize) != height)
                        throw new IOException("像素缩放未输出完整帧。");
                    byte[] rgb = new byte[width * height * 3];
                    fixed (byte* destination = rgb)
                        for (int row = 0; row < height; row++) Buffer.MemoryCopy(scaled->data[0] + row * scaled->linesize[0], destination + row * width * 3, width * 3, width * 3);
                    if (applySlog)
                    {
                        byte[] lookup = CreateSLogLookupTable();
                        for (int index = 0; index < rgb.Length; index++) rgb[index] = lookup[rgb[index]];
                    }
                    return new KeyframeResult(width, height, rgb, frame->best_effort_timestamp * ffmpeg.av_q2d(stream->time_base), "FFmpeg.AutoGen CPU", _runtimeDirectory!);
                }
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

    public void Dispose() { _initialized = false; }
}
