#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using FFmpeg.AutoGen;
using MediaTools.Core;
using MediaTools.Core.Logging;
using MediaTools.Services.AssetParser;

namespace MediaTools.Services.Orientation;

public sealed record KeyframeResult(int Width, int Height, byte[] Rgb, double TimestampSeconds,
    string Decoder, string RuntimeDirectory);

/// <summary>
/// 定位 FFmpeg shared runtime；拒绝运行库缺失时自动启动 ffmpeg.exe。
/// 条件编译说明：标准三件套安装包以 <c>MediaToolsLite=true</c> 构建，默认不编译本文件
/// （对应 <c>#if MEDIATOOLS_BUNDLED_MEDIA</c> 分支），保留供完整版构建与全量自测验证使用。
/// </summary>
public sealed unsafe class FastKeyframeExtractor
{
    private readonly string? _runtimeDirectory;
    private readonly int _decoderThreads;
    private static readonly string[] Libraries = { "avcodec-62.dll", "avformat-62.dll", "avutil-60.dll", "swscale-9.dll", "swresample-6.dll" };

    public FastKeyframeExtractor() : this(0) { }

    public FastKeyframeExtractor(int decoderThreads)
    {
        _decoderThreads = decoderThreads > 0 ? decoderThreads : Math.Clamp(Environment.ProcessorCount / 4, 1, 4);
        _runtimeDirectory = LocateRuntime();
    }

    public bool IsAvailable => _runtimeDirectory != null && InProcessMediaProbe.IsAvailable;

    public static string? LocateRuntime()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "ffmpeg-shared");
        return Libraries.All(name => File.Exists(Path.Combine(directory, name))) ? directory : null;
    }

    private static int _loggedRoute;

    private static void LogRouteOnce(string route)
    {
        if (Interlocked.Exchange(ref _loggedRoute, 1) == 0)
            AppLog.Info("Sorter", "关键帧抽取通道：" + route);
    }

    public KeyframeResult Extract(string videoPath, double fraction, Func<bool>? cancelled = null)
    {
        if (cancelled?.Invoke() == true) throw new OperationCanceledException();
        if (fraction is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(fraction));
        bool isolated = AppPaths.IsTestIsolationEnabled;
        string? ffmpeg = isolated
            ? LocalThumbnailBackend.ResolveIsolatedTool("ffmpeg.exe")
            : LocalThumbnailBackend.ResolveFfmpegPath();
        // 显式选路：仅随包库离线场景走 AutoGen 进程内解码；有可用 ffmpeg 工具（含隔离根 Tools）时走 Rust。
        if (_runtimeDirectory is not null && ffmpeg is null)
        {
            LogRouteOnce("AutoGen 随包库离线通道（" + _runtimeDirectory + "）");
            if (!IsAvailable) throw new DllNotFoundException("缺少完整的 FFmpeg shared 运行库，无法在进程内抽帧。");
            return ExtractOfflineAutoGen(videoPath, fraction, cancelled);
        }
        if (ffmpeg is null)
            throw new DllNotFoundException("缺少完整的 FFmpeg shared 运行库，无法在进程内抽帧。");
        LogRouteOnce("Rust media.keyframe.batch（" + ffmpeg + "）");
        return ExtractRust(ffmpeg, videoPath, fraction, cancelled);
    }

    private KeyframeResult ExtractRust(string ffmpegPath, string videoPath, double fraction, Func<bool>? cancelled)
    {
        string stageRoot = Path.Combine(AppPaths.AppFolder, "native-stage");
        string stageDir = Path.Combine(stageRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stageDir);
        try
        {
            string rgbPath = Path.Combine(stageDir, "keyframe.rgb");
            string? ffprobe = LocalThumbnailBackend.ResolveFfprobePath();
            try
            {
                var batch = LocalThumbnailBackend.ExtractKeyframes(
                    ffmpegPath, ffprobe ?? string.Empty,
                    new[] { (videoPath, fraction, rgbPath, 0) }, _decoderThreads, cancelled);
                LocalThumbnailBackend.KeyframeData data = LocalThumbnailBackend.RequireSingle(batch, CancellationToken.None);
                byte[] rgb = File.ReadAllBytes(rgbPath);
                const int size = 384;
                if (rgb.Length != size * size * 3)
                    throw new IOException($"目标位置未解出视频帧。（像素长度 {rgb.Length}）");
                string runtimeDirectory = Path.GetDirectoryName(ffmpegPath) ?? string.Empty;
                return new KeyframeResult(size, size, rgb, data.TimestampSeconds, data.Decoder, runtimeDirectory);
            }
            catch (InvalidDataException error)
            {
                throw new IOException(error.Message, error);
            }
            catch (TimeoutException error)
            {
                throw new IOException("视频抽帧超时。", error);
            }
        }
        finally
        {
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); } catch { }
        }
    }

    private KeyframeResult ExtractOfflineAutoGen(string videoPath, double fraction, Func<bool>? cancelled)
    {
        AVFormatContext* format = null;
        AVCodecContext* codec = null;
        AVPacket* packet = null;
        AVFrame* frame = null;
        AVFrame* scaled = null;
        SwsContext* scaler = null;
        AVDictionary* options = null;
        try
        {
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
            codec->thread_count = _decoderThreads;
            codec->skip_loop_filter = AVDiscard.AVDISCARD_ALL;
            status = ffmpeg.avcodec_open2(codec, decoder, &options);
            if (status < 0) throw new IOException("无法打开视频解码器：" + status);
            long duration = stream->duration > 0 ? stream->duration : (long)(format->duration / (ffmpeg.AV_TIME_BASE * ffmpeg.av_q2d(stream->time_base)));
            long target = (long)(Math.Max(0, duration) * fraction);
            if (stream->start_time != ffmpeg.AV_NOPTS_VALUE) target += stream->start_time;
            if (ffmpeg.av_seek_frame(format, streamIndex, target, ffmpeg.AVSEEK_FLAG_BACKWARD) < 0)
                throw new IOException("无法定位关键帧。");
            ffmpeg.avcodec_flush_buffers(codec);
            packet = ffmpeg.av_packet_alloc(); frame = ffmpeg.av_frame_alloc(); scaled = ffmpeg.av_frame_alloc();
            if (packet == null || frame == null || scaled == null) throw new OutOfMemoryException("无法分配视频帧缓冲区。");
            const int width = 416, height = 416;
            scaled->format = (int)AVPixelFormat.AV_PIX_FMT_RGB24; scaled->width = width; scaled->height = height;
            if (ffmpeg.av_frame_get_buffer(scaled, 1) < 0) throw new IOException("无法分配缩放后帧缓冲区。");
            bool draining = false;
            while (cancelled?.Invoke() != true)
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
                if (status < 0) throw new IOException("解码视频帧失败：" + status);
                {
                    long frameTimestamp = frame->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE
                        ? frame->best_effort_timestamp : frame->pts;
                    if (frameTimestamp != ffmpeg.AV_NOPTS_VALUE && frameTimestamp + 1 < target)
                    {
                        ffmpeg.av_frame_unref(frame);
                        continue;
                    }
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
                        AVPixelFormat.AV_PIX_FMT_RGB24, (int)SwsFlags.SWS_BILINEAR, null, null, null);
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
                    const int size = 384, margin = (width - size) / 2;
                    byte[] rgb = new byte[size * size * 3];
                    fixed (byte* destination = rgb)
                        for (int row = 0; row < size; row++) Buffer.MemoryCopy(scaled->data[0] + (row + margin) * scaled->linesize[0] + margin * 3,
                            destination + row * size * 3, size * 3, size * 3);
                    return new KeyframeResult(size, size, rgb, frame->best_effort_timestamp * ffmpeg.av_q2d(stream->time_base), "FFmpeg.AutoGen CPU", _runtimeDirectory!);
                }
            }
            if (cancelled?.Invoke() == true) throw new OperationCanceledException();
            throw new IOException("目标位置未解出视频帧。");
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

}
