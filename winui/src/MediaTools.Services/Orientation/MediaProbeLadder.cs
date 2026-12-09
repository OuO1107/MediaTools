#nullable enable
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using MediaTools.Modules.Sorter.Probing;

namespace MediaTools.Services.Orientation;

/// <summary>
/// 视频宽高/旋转探测阶梯的<b>唯一实现</b>（快速模式与准确模式共用同一条决策链）：
/// <list type="number">
/// <item>纯托管容器头 <see cref="ContainerHeaderProbe"/>（mp4/mov/m4v/3gp/mkv/webm/avi，几 KB 出结果）；</item>
/// <item>进程内 avformat <see cref="InProcessMediaProbe"/>（随包 avformat-62/avutil-60，不起外部进程）；</item>
/// <item>只有调用方确实配置了 ffprobe.exe 时，才起一次外部进程兜底。</item>
/// </list>
/// 之前这套阶梯在快速模式与准确模式里各写了一遍，两边对「容器头判不出时算不算待确认」的口径已经漂移；
/// 现在统一成：任何一级判不出（含显示矩阵非正交旋转）就往下走，全判不出就返回 null，
/// 由调用方把文件留在原地待人工确认，<b>绝不用扩展名或文件名猜方向</b>。
///
/// <para><b>旋转角契约</b>：返回的 <see cref="MediaProbeResult.Rotation"/> 一律是
/// <b>显示旋转角</b>（0/90/180/270，即“要横竖互换就 ±90”的那个角），
/// 调用方不要再自己做一次 360 减或取模——同一段换算原来在两个文件里各写了一份，正是方向判反的诱因。</para>
/// </summary>
public static class MediaProbeLadder
{
    /// <summary>容器/流里记录的矩阵角 → 显示旋转角（0/90/180/270）。</summary>
    public static int DisplayRotation(int rotation) => (360 - rotation % 360) % 360;

    /// <summary>进程内两级探测（容器头优先、avformat 兜底）；判不出返回 null。</summary>
    public static MediaProbeResult? ProbeInProcess(string path)
    {
        if (ContainerHeaderProbe.TryProbe(path, out MediaProbeResult header)
            && header.Ok && !header.Review && header.Width > 0 && header.Height > 0)
        {
            header.Rotation = DisplayRotation(header.Rotation);
            // Source 统一成“阶梯第几级”的标签（容器细节仍在 Container 里），页面与报告的取值口径不变。
            header.Source = "container-header";
            return header;
        }
        if (InProcessMediaProbe.TryProbe(path, out MediaProbeResult inProcess)
            && inProcess.Ok && inProcess.Width > 0 && inProcess.Height > 0)
        {
            inProcess.Rotation = DisplayRotation(inProcess.Rotation);
            inProcess.Source = "avformat";
            return inProcess;
        }
        return null;
    }

    /// <summary>
    /// 三级阶梯：进程内两级 → 外部 ffprobe（仅当 <paramref name="ffprobePath"/> 有效）。
    /// 全判不出返回 null；ffprobe 能启动但读不出结果时抛 <see cref="IOException"/> 说明真实原因。
    /// </summary>
    public static MediaProbeResult? Probe(string path, string? ffprobePath)
    {
        MediaProbeResult? inProcess = ProbeInProcess(path);
        if (inProcess is not null) return inProcess;
        if (string.IsNullOrWhiteSpace(ffprobePath)) return null;
        return ProbeWithFfprobe(ffprobePath!, path);
    }

    /// <summary>ffprobe 的 rotation 已经是显示旋转角（只需把负数取正），与容器矩阵相反。</summary>
    private static MediaProbeResult ProbeWithFfprobe(string ffprobePath, string path)
    {
        var start = new ProcessStartInfo(ffprobePath)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string argument in new[]
        {
            "-v", "error", "-select_streams", "v:0", "-show_entries",
            "stream=width,height:stream_tags=rotate:stream_side_data=rotation", "-of", "json", path
        }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("无法启动 ffprobe。");
        var stderr = process.StandardError.ReadToEndAsync();
        string json = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new IOException("视频元数据读取失败：" + stderr.GetAwaiter().GetResult());
        using var document = JsonDocument.Parse(json);
        JsonElement stream = document.RootElement.GetProperty("streams")[0];
        int width = stream.GetProperty("width").GetInt32(), height = stream.GetProperty("height").GetInt32();
        if (width <= 0 || height <= 0) throw new IOException("视频像素尺寸无效。");
        int rotation = 0;
        if (stream.TryGetProperty("tags", out var tags) && tags.TryGetProperty("rotate", out var rotate))
            int.TryParse(rotate.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out rotation);
        if (stream.TryGetProperty("side_data_list", out var sideData))
            foreach (JsonElement side in sideData.EnumerateArray())
                if (side.TryGetProperty("rotation", out var value)) rotation = (int)Math.Round(value.GetDouble());
        int display = ((rotation % 360) + 360) % 360;
        return new MediaProbeResult
        {
            Ok = true,
            Width = width,
            Height = height,
            Rotation = display,
            Container = "ffprobe",
            Source = "ffprobe",
            DisplayWidth = display % 180 == 0 ? width : height,
            DisplayHeight = display % 180 == 0 ? height : width
        };
    }
}
