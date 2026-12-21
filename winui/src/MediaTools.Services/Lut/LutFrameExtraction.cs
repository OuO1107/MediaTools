#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Services.Lut;

/// <summary>抽帧尝试：mode = preroll / input / output / tail，见 <see cref="LutFrameExtraction.BuildArguments"/>。</summary>
public sealed record LutFrameAttempt(string Mode, long SeekMilliseconds)
{
    public string Description => Mode switch
    {
        "preroll" => $"输入定位前滚 {Format(SeekMilliseconds)}",
        "input" => $"输入定位 {Format(SeekMilliseconds)}",
        "output" => $"输出精确定位 {Format(SeekMilliseconds)}",
        _ => "片尾 -sseof 兜底"
    };

    private static string Format(long milliseconds) => TimeSpan.FromMilliseconds(milliseconds).ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);
}

public sealed record LutFramePlan(long RequestedMilliseconds, long SafeMilliseconds, long DurationMilliseconds, IReadOnlyList<LutFrameAttempt> Attempts);

/// <summary>
/// #5 根治：视频抽帧的「安全时间戳 + 多级容错」阶梯。
/// 病根是把 -ss 放在 -i 之前做输入定位，且位置被夹到「时长 − 1 帧」（= 文件最后一帧），
/// 正好落进长视频（如 2h48m）尾部没有完整收尾的 GOP，于是 h264 报
/// <c>Invalid NAL unit size / missing picture in access unit</c> 整帧失败。
/// 这里：① 时间戳离片尾至少留 <see cref="TailMarginMilliseconds"/>；② 一次失败自动换 6 种定位方式重试；
/// ③ 全程 -err_detect ignore_err -fflags +discardcorrupt，坏包不再一票否决；④ 全失败给人话提示。
/// </summary>
public static class LutFrameExtraction
{
    public const long TailMarginMilliseconds = 500;
    public const int DefaultMaxWidth = 900;
    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    /// <summary>离片尾至少留安全余量，避免戳进损坏的尾包；时长未知（≤0）时只夹下界，绝不退化成第 0 帧。</summary>
    public static long ClampToSafe(long position, long duration) => duration <= 0
        ? Math.Max(0, position)
        : Math.Max(0, Math.Min(position, Math.Max(0, duration - TailMarginMilliseconds)));

    /// <summary>六种定位方式的阶梯，去重后返回。duration&lt;=0（未知时长）时不做片尾夹紧。</summary>
    public static LutFramePlan Plan(long position, long duration)
    {
        long safe = ClampToSafe(position, duration);
        var attempts = new List<LutFrameAttempt>();
        void Add(string mode, long milliseconds)
        {
            long clamped = ClampToSafe(milliseconds, duration);
            if (attempts.Any(existing => existing.Mode == mode && existing.SeekMilliseconds == clamped)) return;
            attempts.Add(new LutFrameAttempt(mode, clamped));
        }
        Add("preroll", safe);
        Add("input", safe);
        Add("output", safe);
        Add("input", safe - 500);
        Add("input", safe - 1000);
        attempts.Add(new LutFrameAttempt("tail", 1500));
        return new LutFramePlan(position, safe, Math.Max(0, duration), attempts);
    }

    /// <summary>按尝试项拼 FFmpeg 参数；-ss 在 -i 之后即「输出精确定位」，可绕过坏索引。</summary>
    public static string BuildArguments(LutFrameAttempt attempt, string videoPath, string outputPath, int maxWidth, string? filter)
    {
        // preroll：先粗跳到目标前 2 秒（保证落在关键帧之前），再用输出定位精确推进到目标。
        long lead = Math.Max(0, attempt.SeekMilliseconds - 2000);
        string timeline = attempt.Mode switch
        {
            "preroll" => $"-ss {Seconds(lead)} -i {Quote(videoPath)} -ss {Seconds(attempt.SeekMilliseconds - lead)}",
            "output" => $"-i {Quote(videoPath)} -ss {Seconds(attempt.SeekMilliseconds)}",
            "tail" => $"-sseof -{Seconds(attempt.SeekMilliseconds)} -i {Quote(videoPath)}",
            _ => $"-ss {Seconds(attempt.SeekMilliseconds)} -i {Quote(videoPath)}"
        };
        return "-hide_banner -loglevel warning -nostdin -y -an -sn -dn -err_detect ignore_err"
            + " -fflags +discardcorrupt+genpts " + timeline
            + " -map 0:v:0 -frames:v 1 -vf " + Quote(filter ?? LutPreviewSizing.BuildContainFilter(maxWidth, maxWidth))
            + " -threads 2 " + Quote(outputPath);
    }

    /// <summary>
    /// 执行抽帧阶梯，任何一级产出合法 PNG 就返回 true；全部失败返回 false 并给出人话 <paramref name="error"/>。
    /// </summary>
    public static bool TryExtract(string ffmpegPath, string videoPath, long position, long duration,
        string outputPath, int maxWidth, out string error, Action<string>? log = null,
        Func<bool>? cancelled = null, TimeSpan? perAttemptTimeout = null, Action<LutFrameAttempt>? onAttempt = null,
        string? filter = null)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
        {
            error = "未找到 FFmpeg，请在「工具设置」里填写 ffmpeg.exe 路径（应用不会自动安装）。";
            return false;
        }
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
        {
            error = "参考视频不存在或已被移动：" + videoPath;
            return false;
        }
        string? directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        LutFramePlan plan = Plan(position, duration);
        log?.Invoke($"抽帧容错策略：路径={videoPath} 目标={position}ms 安全值={plan.SafeMilliseconds}ms 时长={duration}ms；片尾安全余量={TailMarginMilliseconds}ms，前滚定位，忽略损坏包解码，失败后逐级回退。");
        TimeSpan timeout = perAttemptTimeout ?? TimeSpan.FromSeconds(duration > 0 && duration < 60_000 ? 30 : 45);
        var failures = new List<string>();
        string tail = string.Empty;
        int attemptIndex = 0;
        foreach (LutFrameAttempt attempt in plan.Attempts)
        {
            if (cancelled?.Invoke() == true) return false;
            attemptIndex++;
            log?.Invoke($"抽帧尝试 {attemptIndex}/{plan.Attempts.Count}：{attempt.Description}");
            onAttempt?.Invoke(attempt);
            DeleteQuietly(outputPath);
            string arguments = BuildArguments(attempt, videoPath, outputPath, maxWidth, filter);
            if (Run(ffmpegPath, arguments, timeout, cancelled, out tail, log) && IsValidPng(outputPath))
            {
                log?.Invoke($"抽帧成功：{attempt.Description}（目标 {position}ms，安全值 {plan.SafeMilliseconds}ms）");
                if (attemptIndex > 1) log?.Invoke($"抽帧回退成功：第{attemptIndex}级，{attempt.Description}");
                return true;
            }
            failures.Add($"{attempt.Description} → {(tail.Length > 0 ? tail : "无有效输出")}");
            log?.Invoke($"抽帧重试：{attempt.Description} 未取到有效帧。{tail}");
            if (cancelled?.Invoke() == true) return false;
        }
        error = "视频当前帧提取失败：已按 " + plan.Attempts.Count + " 种安全定位全部重试，仍未取到有效画面。"
            + Environment.NewLine + "建议：把进度条往前拖一点（离片尾留 0.5 秒以上），或确认该视频尾部没有写坏。"
            + (tail.Length > 0 ? Environment.NewLine + "FFmpeg 最后提示：" + tail : string.Empty)
            + Environment.NewLine + "尝试记录：" + Environment.NewLine + string.Join(Environment.NewLine, failures);
        return false;
    }

    /// <summary>打开 PNG 校验签名与尺寸，挡住「ffmpeg 退出码 0 但写出半个文件」。</summary>
    public static bool IsValidPng(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var info = new FileInfo(path);
            if (info.Length < 128) return false;
            using var stream = File.OpenRead(path);
            var head = new byte[PngSignature.Length];
            if (stream.Read(head, 0, head.Length) != head.Length) return false;
            return head.AsSpan().SequenceEqual(PngSignature);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool Run(string ffmpegPath, string arguments, TimeSpan timeout, Func<bool>? cancelled,
        out string tail, Action<string>? log)
    {
        tail = string.Empty;
        var start = new ProcessStartInfo(ffmpegPath, arguments)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        using Process? process = Process.Start(start);
        if (process is null) { tail = "无法启动 ffmpeg 进程。"; return false; }
        Task<string> error = process.StandardError.ReadToEndAsync();
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        var clock = Stopwatch.StartNew();
        bool killed = false;
        while (!process.HasExited)
        {
            if (cancelled?.Invoke() == true || clock.Elapsed > timeout)
            {
                try { process.Kill(true); } catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                killed = true;
                break;
            }
            Thread.Sleep(20);
        }
        if (!process.WaitForExit(5000)) { tail = "ffmpeg 未在 5 秒内退出。"; return false; }
        string lines = Tail(error.GetAwaiter().GetResult() + output.GetAwaiter().GetResult(), 6);
        if (killed)
        {
            tail = cancelled?.Invoke() == true ? "已取消。" : $"超过 {timeout.TotalSeconds:0} 秒未完成，已终止。";
            return false;
        }
        tail = lines;
        if (process.ExitCode != 0) return false;
        log?.Invoke("ffmpeg: " + lines.Replace('\r', ' ').Replace('\n', ' '));
        return true;
    }

    private static string Tail(string text, int count)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        string[] lines = text.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return string.Join(Environment.NewLine, lines.TakeLast(count).Select(line => line.Trim())).Trim();
    }

    private static void DeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";

    private static string Seconds(long milliseconds) =>
        (milliseconds / 1000.0).ToString("0.000", CultureInfo.InvariantCulture);
}
