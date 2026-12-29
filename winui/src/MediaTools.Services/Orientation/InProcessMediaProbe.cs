#nullable enable
using System;
using System.IO;
using FFmpeg.AutoGen;
using System.Threading;
using MediaTools.Core;
using MediaTools.Core.Logging;
using MediaTools.Modules.Sorter.Probing;
using MediaTools.Services.AssetParser;
using MediaTools.Services.Native;

namespace MediaTools.Services.Orientation;

/// <summary>
/// 进程内 avformat 探测：在**不启动任何外部进程**的前提下取得首条视频轨的宽高与旋转。
///
/// <para><b>为什么要它</b>：<see cref="ContainerHeaderProbe"/> 覆盖了 ISO BMFF / Matroska / AVI
/// 这些占绝大多数的容器；剩下 <c>.ts/.m2ts/.mts/.mpg/.wmv/.flv/.vob/.rm/.rmvb</c> 等
/// 没有纯托管解析器。改造前这些格式一律回落 <c>ffprobe.exe</c>——干净电脑上没装 ffprobe
/// 时整批素材就全部掉进“待人工确认”。这里改用已经随包分发的
/// <c>avformat-62 / avutil-60</c> 在进程内解封装，于是“没装 ffprobe 也能分横竖方”成立。</para>
///
/// <para><b>只读元数据</b>：不创建解码器、不解码任何一帧，只 <c>avformat_open_input</c> +
/// <c>avformat_find_stream_info</c> 后读 <c>codecpar</c> 与 display matrix，用完立刻释放。</para>
/// </summary>
public static unsafe class InProcessMediaProbe
{
    private static readonly object Gate = new();
    private static bool _initialized;
    private static bool _failureLogged;

    /// <summary>进程内 avformat 是否可用（随包 DLL 齐且能初始化）。</summary>
    public static bool IsAvailable
    {
        get { EnsureInitialized(); return _initialized; }
    }

    private static void EnsureInitialized()
    {
        if (_initialized) return;
        lock (Gate)
        {
            if (_initialized) return;
            string? directory = FastKeyframeExtractor.LocateRuntime();
            if (directory is null) return;
            try
            {
                ffmpeg.RootPath = directory;
                _ = ffmpeg.av_version_info();
                ffmpeg.avformat_network_init();
                _initialized = true;
            }
            catch (Exception error) when (error is IOException or BadImageFormatException
                or DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
            {
                // 运行库缺件或版本不匹配：安全停用，由调用方判“待确认”，绝不猜方向。
                // 但必须留一次痕迹，否则现场只看到“整批素材全部待确认”，查不出是运行库没加载。
                _initialized = false;
                if (!_failureLogged)
                {
                    _failureLogged = true;
                    AppLog.Warn("Sorter", "进程内 avformat 不可用（" + directory + "）：" + error.Message + "；相关视频将留在原地待确认。");
                }
            }
        }
    }

    private static int _loggedRoute;

    private static void LogRouteOnce(string route)
    {
        if (Interlocked.Exchange(ref _loggedRoute, 1) == 0)
            AppLog.Info("Sorter", "本地媒体探测通道：" + route);
    }

    private static bool IsHeaderProbeExtension(string path)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        return extension is ".mp4" or ".mov" or ".m4v" or ".3gp" or ".mkv" or ".webm" or ".avi";
    }

    /// <summary>
    /// 读首条视频轨的宽高与旋转。返回 false 表示“本机无法在进程内判定”，
    /// 调用方应把文件留在原地待确认（绝不用扩展名猜方向）。
    /// </summary>
    public static bool TryProbe(string path, out MediaProbeResult result)
    {
        result = new MediaProbeResult();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
        bool isolated = AppPaths.IsTestIsolationEnabled;
        string? ffprobe = isolated
            ? LocalThumbnailBackend.ResolveIsolatedTool("ffprobe.exe")
            : LocalThumbnailBackend.ResolveFfprobePath();
        bool isolatedTools = isolated && (LocalThumbnailBackend.ResolveIsolatedTool("ffprobe.exe") is not null
            || LocalThumbnailBackend.ResolveIsolatedTool("ffmpeg.exe") is not null);
        bool runtimeAvailable = IsAvailable;
        // 显式选路：隔离根配置了可用 Tools 或非隔离有工具时走 Rust；仅随包库无 exe 或 Rust 无工具无法解析该容器时走 AutoGen 离线通道。
        bool useOffline = runtimeAvailable && !isolatedTools
            && (isolated || (ffprobe is null && !IsHeaderProbeExtension(path)));
        if (useOffline)
        {
            LogRouteOnce("AutoGen 随包库离线通道（" + (FastKeyframeExtractor.LocateRuntime() ?? string.Empty) + "）");
            return TryProbeOfflineAutoGen(path, out result);
        }
        LogRouteOnce("Rust media.probe.batch" + (ffprobe is null ? "（进程内容器头）" : "（容器头 + ffprobe）"));
        return TryProbeRust(path, ffprobe ?? string.Empty, out result);
    }

    private static bool TryProbeRust(string path, string ffprobePath, out MediaProbeResult result)
    {
        result = new MediaProbeResult();
        try
        {
            NativeBatch<LocalThumbnailBackend.ProbeData> batch = LocalThumbnailBackend.ProbeVideos(
                ffprobePath, new[] { (path, 0) }, CancellationToken.None);
            if (batch.Items.Length != 1 || batch.Items[0].Index != 0) return false;
            NativeItem<LocalThumbnailBackend.ProbeData> item = batch.Items[0];
            if (item.Cancelled || item.TimedOut || item.Data is null) return false;
            LocalThumbnailBackend.ProbeData data = item.Data;
            if (data.Review)
            {
                result.Review = true;
                result.Error = data.Error ?? "显示矩阵不是纯正交旋转，须人工核对";
                return false;
            }
            if (!item.Ok || data.Width is not long widthValue || data.Height is not long heightValue) return false;
            if (widthValue <= 0 || heightValue <= 0 || widthValue > int.MaxValue || heightValue > int.MaxValue) return false;
            int width = (int)widthValue, height = (int)heightValue;
            long displayValue = data.DisplayWidth ?? widthValue;
            if (displayValue < 1 || displayValue > int.MaxValue) return false;
            result.Ok = true;
            result.Width = width;
            result.Height = height;
            result.Rotation = (int)data.Rotation;
            result.DisplayWidth = (int)displayValue;
            result.DisplayHeight = (int)(data.DisplayHeight ?? heightValue);
            result.DurationSeconds = data.DurationSeconds;
            result.Container = "avformat";
            result.Source = "avformat";
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or BadImageFormatException or DllNotFoundException or EntryPointNotFoundException
            or InvalidOperationException or NotSupportedException or TimeoutException)
        {
            return false;
        }
    }

    private static bool TryProbeOfflineAutoGen(string path, out MediaProbeResult result)
    {
        result = new MediaProbeResult();
        if (!IsAvailable) return false;

        AVFormatContext* format = null;
        try
        {
            if (ffmpeg.avformat_open_input(&format, path, null, null) < 0 || format == null) return false;
            if (ffmpeg.avformat_find_stream_info(format, null) < 0) return false;

            int index = 0;
            while (index < format->nb_streams && format->streams[index]->codecpar->codec_type != AVMediaType.AVMEDIA_TYPE_VIDEO) index++;
            if (index >= format->nb_streams) return false;

            AVStream* stream = format->streams[index];
            if (stream == null || stream->codecpar == null) return false;
            int width = stream->codecpar->width;
            int height = stream->codecpar->height;
            if (width <= 0 || height <= 0) return false;

            int rotation = 0;
            // FFmpeg 7+ 把流级 side data 移到 AVCodecParameters.coded_side_data（AVStream.side_data 已移除）。
            AVPacketSideData* sideData = ffmpeg.av_packet_side_data_get(stream->codecpar->coded_side_data,
                stream->codecpar->nb_coded_side_data, AVPacketSideDataType.AV_PKT_DATA_DISPLAYMATRIX);
            if (sideData != null && sideData->data != null && (long)sideData->size >= 9 * sizeof(int))
            {
                int degrees = DisplayMatrixRotation((int*)sideData->data);
                if (degrees == int.MinValue)
                {
                    // 显示矩阵不是正交旋转（裁切/镜像等）：交给待确认，绝不硬猜。
                    result.Review = true;
                    result.Error = "显示矩阵不是纯正交旋转，须人工核对";
                    return false;
                }
                rotation = degrees;
            }

            result.Ok = true;
            result.Width = width;
            result.Height = height;
            var aspect = ffmpeg.av_guess_sample_aspect_ratio(format, stream, null);
            double displayWidth = aspect.num > 0 && aspect.den > 0 ? Math.Round(width * ffmpeg.av_q2d(aspect)) : width;
            if (displayWidth < 1 || displayWidth > int.MaxValue) return false;
            result.DisplayWidth = (int)displayWidth;
            result.DisplayHeight = height;
            result.DurationSeconds = stream->duration > 0 ? stream->duration * ffmpeg.av_q2d(stream->time_base)
                : format->duration > 0 ? format->duration / (double)ffmpeg.AV_TIME_BASE : 0;
            result.Rotation = rotation;
            result.Container = "avformat";
            result.Source = "avformat";
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or BadImageFormatException or DllNotFoundException or EntryPointNotFoundException
            or InvalidOperationException or NotSupportedException)
        {
            // 原生调用失败绝不冒泡到扫描主流程；result 已是新建的空结果，不需要再赋一次。
            return false;
        }
        finally
        {
            if (format != null) ffmpeg.avformat_close_input(&format);
        }
    }

    /// <summary>
    /// 用 display matrix 的前两个元素算旋转角，算法与 libavutil <c>av_display_rotation_get</c> 一致：
    /// <c>rotation = -atan2(m1/s1, m0/s0)</c>，元素是 16.16 定点数。
    /// 非正交矩阵返回 <see cref="int.MinValue"/> 表示“不能当纯旋转处理”。
    /// </summary>
    internal static int DisplayMatrixRotation(int* matrix)
    {
        double m0 = matrix[0] / 65536.0, m1 = matrix[1] / 65536.0;
        double m3 = matrix[3] / 65536.0, m4 = matrix[4] / 65536.0;
        double s0 = Math.Sqrt(m0 * m0 + m3 * m3);
        double s1 = Math.Sqrt(m1 * m1 + m4 * m4);
        if (s0 == 0 || s1 == 0 || m0 * m4 - m1 * m3 <= 0 || Math.Abs(m0 * m1 + m3 * m4) > s0 * s1 * .001) return int.MinValue;
        double degrees = -Math.Atan2(m1 / s1, m0 / s0) * 180.0 / Math.PI;
        if (degrees < 0) degrees += 360.0;
        int snapped = (int)Math.Round(degrees / 90.0) * 90;
        if (Math.Abs(degrees - snapped) > 0.5) return int.MinValue;
        return ((snapped % 360) + 360) % 360;
    }
}
